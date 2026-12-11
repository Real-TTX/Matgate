namespace Matgate.Agent;

// The screen of an agent's machine in the browser: H.264 from the agent, decoded by the browser itself
// (WebCodecs) onto a canvas; mouse, keyboard and touch go back as input; sound as Opus (or PCM); the
// clipboard works both ways - text, pictures and files. Its own small page, opened as a shell tab.
public static class AgentScreenPage
{
    public const string Html = """
        <!doctype html>
        <html lang="__LANG__">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover, interactive-widget=resizes-content">
        <title>__TITLE__</title>
        <style>
            html, body { background: #0b0f0d; color: #d8e0dc; height: 100%; margin: 0; overflow: hidden; }
            body { box-sizing: border-box; display: flex; flex-direction: column; font: 13px system-ui, sans-serif; }
            .bar { align-items: center; border-bottom: 1px solid #263029; display: flex; flex: 0 0 auto; gap: 6px; min-height: 36px; padding: 0 8px; }
            .bar strong { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .status { color: #8fa39a; flex: 1 1 auto; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .status.bad { color: #f0a92b; }
            /* The mode of a desk session (docs/thixdesk-plan.md, step 10): a pill that says it - watching is amber, controlling green. */
            .desk-mode { border: 1px solid #5b6b63; border-radius: 999px; flex: 0 0 auto; font-size: 12px; font-weight: 600; padding: 2px 10px; white-space: nowrap; }
            .desk-mode[data-mode="view"] { background: rgba(240, 169, 43, .14); border-color: #f0a92b; color: #f6c36a; }
            .desk-mode[data-mode="control"] { background: rgba(79, 138, 108, .18); border-color: #4f8a6c; color: #9fe0bd; }
            button.desk-request { border-color: #f0a92b; color: #f6c36a; flex: 0 0 auto; }
            button.desk-request[disabled] { cursor: default; opacity: .7; }
            /* Step 11 B: "Offer permanent access" - only in a running QuickDesk session, only where the server says it can. */
            button.desk-permanent { border-color: #9333ea; color: #d2b0f7; flex: 0 0 auto; }
            button.desk-permanent[disabled] { cursor: default; opacity: .7; }
            /* Step 11 B: while the customer is asked about permanent access the host drops all input of the viewer - said on the picture, and the pointer shows it. */
            .desk-paused { background: rgba(147, 51, 234, .88); border-radius: 999px; color: #fff; font-weight: 600; left: 50%; max-width: calc(100% - 32px); padding: 6px 16px; pointer-events: none; position: absolute; text-align: center; top: 12px; transform: translateX(-50%); z-index: 5; }
            /* In full screen the bar comes down over the top edge: the note moves below it, and (z-index 5 against the bar's 6) never covers it. */
            body.fs .bar.show ~ #stage .desk-paused { top: 48px; }
            body.input-paused canvas#screen { cursor: not-allowed !important; }
            /* The viewer sits at the PC it shows (the picture shows itself): said on the picture, with the way to control it all the same. */
            .self-view { align-items: center; background: rgba(176, 106, 16, .92); border-radius: 12px; color: #fff; display: flex; flex-wrap: wrap; gap: 10px; justify-content: center; left: 50%; max-width: min(640px, calc(100% - 32px)); padding: 8px 14px; position: absolute; text-align: center; top: 12px; transform: translateX(-50%); z-index: 5; }
            .self-view span { font-weight: 600; }
            .self-view button { background: rgba(0, 0, 0, .25); border-color: rgba(255, 255, 255, .6); color: #fff; }
            body.fs .bar.show ~ #stage .self-view { top: 48px; }
            body.self-locked canvas#screen { cursor: default !important; }
            .stats { color: #8fa39a; flex: 0 0 auto; font-variant-numeric: tabular-nums; white-space: nowrap; }
            button, select { background: #1b2420; border: 1px solid #33413a; border-radius: 6px; color: inherit; cursor: pointer; font: inherit; min-height: 28px; padding: 2px 8px; }
            button:hover, select:hover { background: #24302a; }
            button.icon { align-items: center; display: inline-flex; justify-content: center; min-width: 32px; padding: 2px 6px; }
            button.on { border-color: #4f8a6c; color: #9fe0bd; }
            button svg { height: 18px; width: 18px; }
            #stage { flex: 1 1 auto; min-height: 0; overflow: hidden; position: relative; touch-action: none; user-select: none; -webkit-user-select: none; }
            #frame { left: 0; position: absolute; top: 0; transform-origin: 0 0; }
            #screen { background: #000; display: block; height: 100%; image-rendering: auto; width: 100%; }
            #pointer { left: 0; pointer-events: none; position: absolute; top: 0; }
            #sink { border: 0; caret-color: transparent; color: transparent; font-size: 16px; height: 1px; left: 0; opacity: 0; outline: 0; padding: 0; pointer-events: none; position: fixed; resize: none; top: 0; width: 1px; }
            .notice { align-items: center; background: rgba(11, 15, 13, .82); display: flex; flex-direction: column; gap: 12px; inset: 0; justify-content: center; padding: 24px; position: absolute; text-align: center; }
            .notice p { font-size: 15px; margin: 0; max-width: 460px; }
            .notice-actions { display: flex; flex-wrap: wrap; gap: 10px; justify-content: center; }
            .notice-actions .secondary { background: transparent; border: 1px solid #5b6b63; color: inherit; }
            /* A finger needs more than a mouse. */
            @media (pointer: coarse) { .notice-actions button { min-height: 44px; padding: 4px 16px; } }
            .toast { background: #18211d; border: 1px solid #33413a; border-radius: 10px; bottom: 16px; box-shadow: 0 8px 24px rgba(0,0,0,.5); max-width: min(420px, calc(100% - 32px)); padding: 12px 14px; position: absolute; right: 16px; }
            /* The session's numbers in a corner of the picture: there to be read, never in the way of a click. */
            .perf { background: rgba(11, 15, 13, .62); border-radius: 6px; color: #e6efe9; font: 11px/1.35 ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; left: 8px; padding: 4px 7px; pointer-events: none; position: absolute; text-shadow: 0 1px 1px rgba(0, 0, 0, .6); top: 8px; white-space: pre; z-index: 3; }
            body.fs .perf { top: calc(8px + env(safe-area-inset-top, 0px)); }
            /* Where it stands (the display dialog; kept on this device). */
            .perf.at-top-right, .perf.at-bottom-right { left: auto; right: 8px; text-align: right; }
            .perf.at-bottom-left, .perf.at-bottom-right { bottom: 8px; top: auto; }
            body.fs .perf.at-bottom-left, body.fs .perf.at-bottom-right { bottom: calc(8px + env(safe-area-inset-bottom, 0px)); top: auto; }
            body.fs .perf.at-top-right, body.fs .perf.at-bottom-right { right: calc(8px + env(safe-area-inset-right, 0px)); }
            /* Three sizes: small is one line, medium two, large two and the last minute as a graph. */
            .perf.size-small { font-size: 10px; padding: 2px 6px; }
            .perf-graph { display: none; height: 64px; margin-top: 4px; width: 240px; }
            .perf.size-large { font-size: 12px; padding: 6px 8px; }
            .perf.size-large .perf-graph { display: block; }
            .perf-legend { display: none; font-size: 10px; gap: 10px; margin-top: 2px; }
            .perf.size-large .perf-legend { display: flex; }
            .perf.at-top-right .perf-legend, .perf.at-bottom-right .perf-legend { justify-content: flex-end; }
            .perf-legend i { border-radius: 2px; display: inline-block; height: 3px; margin-right: 4px; vertical-align: middle; width: 10px; }
            .toast ul { list-style: none; margin: 8px 0; max-height: 40vh; overflow: auto; padding: 0; }
            .toast li { align-items: center; display: flex; gap: 8px; justify-content: space-between; padding: 3px 0; }
            .toast li span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .toast a { color: #9fe0bd; white-space: nowrap; }
            .toast .muted { color: #8fa39a; }
            .clip-files { position: relative; }
            .clip-files span { background: #2f6b50; border-radius: 8px; color: #fff; font-size: 10px; line-height: 14px; min-width: 14px; padding: 0 3px; position: absolute; right: -2px; top: -2px; }
            .clip-files span:empty { display: none; }
            /* The key bar wears the colours of the application - taken from the shell when the page is inside it
               (the user's theme, as the on-screen keyboard there), this page's dark ones otherwise. */
            .keys { background: var(--kb-panel, #101613); border-top: 1px solid var(--kb-line, #263029); display: none; flex: 0 0 auto; gap: 5px; overflow-x: auto; overscroll-behavior: contain; touch-action: pan-x; padding: 6px 6px calc(6px + env(safe-area-inset-bottom)); scrollbar-width: none; }
            .keys::-webkit-scrollbar { display: none; }
            .keys button { background: var(--kb-key, #1f2a25); border: 1px solid var(--kb-line, #33413a); border-radius: 8px; box-shadow: none; color: var(--kb-text, #d8e0dc); flex: 0 0 auto; font-size: 15px; font-weight: 500; min-height: 40px; min-width: 44px; padding: 2px 12px; touch-action: manipulation; }
            .keys button:hover { background: var(--kb-key, #1f2a25); }
            .keys button:active, .keys button.on { background: var(--kb-accent, #2f6b50); border-color: var(--kb-accent, #4f8a6c); color: var(--kb-on, #fff); }
            /* Below the bar nothing has to stay clear on top of the device's keyboard - nor inside the shell,
               which keeps the safe area of the screen clear itself (the bar had a gap taller than its buttons). */
            .keys.kb, body.in-shell .keys { padding-bottom: 6px; }
            .keys .keys-setup { align-items: center; background: transparent; border-color: transparent; color: var(--kb-text, #8fa39a); display: inline-flex; justify-content: center; opacity: .7; padding: 2px 8px; }
            /* Inside the shell the bar comes with the device's keyboard, without being asked for. */
            body.embedded .keys.kb:not(.none) { display: flex !important; }
            @media (pointer: coarse) { .keys { display: flex; } .wide { display: none; } }
            .auth { align-items: center; background: rgba(11, 15, 13, .9); display: flex; inset: 0; justify-content: center; padding: 24px; position: absolute; z-index: 4; }
            .auth form { background: #18211d; border: 1px solid #33413a; border-radius: 12px; display: flex; flex-direction: column; gap: 10px; max-width: 100%; padding: 18px; width: 340px; }
            .auth h2 { font-size: 16px; margin: 0 0 4px; }
            .auth label { color: #8fa39a; display: flex; flex-direction: column; font-size: 12px; gap: 4px; }
            .auth input { background: #0f1412; border: 1px solid #33413a; border-radius: 6px; color: #d8e0dc; font: 14px system-ui, sans-serif; min-height: 32px; padding: 2px 8px; }
            .auth .bad { color: #f0a92b; margin: 0; }
            .auth .row { display: flex; gap: 8px; justify-content: flex-end; margin-top: 6px; }
            .auth button.primary { background: #2f6b50; border-color: #4f8a6c; }
            .hidden { display: none !important; }
            /* Inside Matgate's shell the session toolbar steers the page, as for an RDP session. */
            body.embedded .bar { display: none !important; }
            body.embedded .keys:not(.open) { display: none !important; }
            .keys.open { display: flex; }
            /* Someone who removed every button has no bar. */
            .keys.none { display: none !important; }
            /* The machine's windows: a list over the picture, a sheet on a phone. */
            .windows { align-items: center; background: rgba(11, 15, 13, .72); display: flex; inset: 0; justify-content: center; padding: 16px; position: fixed; z-index: 7; }
            .windows-box { background: #18211d; border: 1px solid #33413a; border-radius: 12px; box-shadow: 0 12px 32px rgba(0,0,0,.5); display: flex; flex-direction: column; max-height: 100%; max-width: 100%; width: 460px; }
            .windows-head { align-items: center; border-bottom: 1px solid #263029; display: flex; gap: 8px; justify-content: space-between; padding: 10px 12px 10px 16px; }
            .windows-head strong { font-size: 15px; }
            .windows-only { align-items: flex-start; border-bottom: 1px solid #263029; cursor: pointer; display: flex; gap: 10px; padding: 10px 16px; }
            .windows-only input { height: 18px; margin: 1px 0 0; width: 18px; }
            .windows-only small { color: #8fa39a; display: block; margin-top: 2px; }
            .windows-list { display: flex; flex-direction: column; gap: 4px; overflow-y: auto; padding: 8px; }
            .windows-row { align-items: flex-start; background: transparent; border-color: transparent; display: flex; flex-direction: column; gap: 2px; min-height: 44px; padding: 6px 10px; text-align: left; }
            .windows-row.on { background: #1f2c26; border-color: #4f8a6c; }
            .windows-name { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .windows-note { color: #8fa39a; font-size: 12px; }
            @media (pointer: coarse) {
                .windows { align-items: flex-end; padding: 0; }
                .windows-box { border-radius: 14px 14px 0 0; max-height: 80%; padding-bottom: env(safe-area-inset-bottom); width: 100%; }
                .windows-row { min-height: 52px; }
            }
            /* Full screen: the picture fills the screen; the bar waits above it and comes down at the top edge, as with RDP. */
            body.fs .bar { background: rgba(16, 22, 19, .96); border: 1px solid #33413a; border-radius: 0 0 10px 10px; border-top: 0; left: 50%; max-width: calc(100% - 24px); position: absolute; top: 0; transform: translate(-50%, calc(-100% - 2px)); transition: transform .18s ease; z-index: 6; }
            body.fs .bar.show { transform: translate(-50%, 0); }
            body.fs .bar strong { max-width: 220px; }
            #handle { display: none; }
            body.fs #handle { background: rgba(159, 224, 189, .5); border: 0; border-radius: 0 0 6px 6px; cursor: pointer; display: block; height: 7px; left: 50%; min-height: 0; padding: 0; position: absolute; top: 0; transform: translateX(-50%); width: 72px; z-index: 5; }
            body.fs .keys { display: none !important; }
            /* Holding a finger still: a ring fills under it; full, it is a right click. */
            .hold-ring { --hold: 400ms; height: 64px; left: 0; margin: -32px 0 0 -32px; opacity: 0; pointer-events: none; position: fixed; top: 0; transform: scale(.7); transition: opacity .12s ease, transform .12s ease; width: 64px; z-index: 20; }
            .hold-ring.show { opacity: 1; transform: scale(1); }
            /* Switched off in the settings: the right click comes all the same. */
            body[data-hold-ring="off"] .hold-ring { display: none; }
            .hold-ring svg { display: block; height: 100%; overflow: visible; transform: rotate(-90deg); width: 100%; }
            .hold-ring .track { fill: rgba(16, 22, 19, .35); stroke: rgba(255, 255, 255, .55); stroke-width: 4; }
            .hold-ring .fill { fill: none; stroke: #9fe0bd; stroke-dasharray: 176; stroke-dashoffset: 176; stroke-linecap: round; stroke-width: 5; }
            .hold-ring.show .fill { animation: hold-fill var(--hold) linear forwards; }
            .hold-ring.done { opacity: 0; transform: scale(1.35); transition: opacity .28s ease, transform .28s ease; }
            .hold-ring.done .fill { animation: none; stroke-dashoffset: 0; }
            @keyframes hold-fill { to { stroke-dashoffset: 0; } }
        </style>
        </head>
        <body data-server="__SERVER__" data-text="__TEXT__" data-kind="__KIND__" data-base="__BASE__" data-keys="__KEYS__" data-quality-default="__QUALITY__" data-right-click="__RIGHTCLICK__" data-hold-ms="__HOLDMS__" data-hold-ring="__HOLDRING__" data-csrf="__CSRF__">
        <div class="bar">
            <button id="home" type="button" class="icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8M12 16v4"/></svg></button>
            <strong>__TITLE__</strong>
            <span id="desk-mode" class="desk-mode hidden" role="status" data-mode=""></span>
            <button id="desk-request" type="button" class="desk-request hidden"></button>
            <button id="desk-permanent" type="button" class="desk-permanent hidden"></button>
            <span id="status" class="status"></span>
            <span id="stats" class="stats wide"></span>
            <select id="monitor" class="hidden"></select>
            <button id="monitor-next" type="button" class="icon hidden"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="5" width="12" height="9" rx="1.5"/><path d="M6 18h4M8 14v4M17 8l4 4-4 4M14 12h7"/></svg></button>
            <select id="resolution" class="wide"></select>
            <select id="quality" class="wide"></select>
            <button id="windows-button" type="button" class="icon hidden"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="7" width="13" height="13" rx="2"/><path d="M8 7V6a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2h-3"/></svg></button>
            <button id="clip-files" type="button" class="icon clip-files hidden"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z"/><path d="M14 3v5h5M12 11v6M9 14l3 3 3-3"/></svg><span></span></button>
            <button id="cad" type="button" class="icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="4" y="11" width="16" height="10" rx="2"/><path d="M8 11V7a4 4 0 0 1 8 0v4"/></svg></button>
            <button id="sound" type="button" class="icon"></button>
            <button id="mic" type="button" class="icon hidden"></button>
            <button id="keyboard" type="button" class="icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="6" width="20" height="12" rx="2"/><path d="M6 10h.01M10 10h.01M14 10h.01M18 10h.01M7 14h10"/></svg></button>
            <button id="fullscreen" type="button" class="icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/></svg></button>
        </div>
        <button id="handle" type="button"></button>
        <div id="stage">
            <div id="frame"><canvas id="screen" width="16" height="9"></canvas><img id="pointer" class="hidden" alt=""></div>
            <div id="notice" class="notice"><p id="notice-text"></p><div class="notice-actions"><button id="notice-action" type="button" class="hidden"></button><button id="notice-action-2" type="button" class="hidden secondary"></button></div></div>
            <div id="toast" class="toast hidden"></div>
            <div id="desk-paused" class="desk-paused hidden" role="status"></div>
            <div id="self-view" class="self-view hidden" role="status"><span id="self-view-text"></span><button id="self-control" type="button"></button></div>
            <div id="perf" class="perf hidden" aria-hidden="true"><div class="perf-text"></div><canvas class="perf-graph"></canvas><div class="perf-legend"></div></div>
            <div id="auth" class="auth hidden">
                <form id="auth-form" autocomplete="off">
                    <h2 id="auth-title"></h2>
                    <p id="auth-failed" class="bad hidden"></p>
                    <label id="auth-user-row"><span></span><input id="auth-user" type="text" autocomplete="off" autocapitalize="off" spellcheck="false"></label>
                    <label id="auth-password-row"><span></span><input id="auth-password" type="password" autocomplete="off"></label>
                    <label id="auth-domain-row"><span></span><input id="auth-domain" type="text" autocomplete="off" autocapitalize="off" spellcheck="false"></label>
                    <div class="row"><button type="submit" class="primary" id="auth-ok"></button><button type="button" id="auth-cancel"></button></div>
                </form>
            </div>
        </div>
        <div class="keys" id="keys"></div>
        <div id="windows" class="windows hidden">
            <div class="windows-box">
                <div class="windows-head"><strong id="windows-title"></strong><button id="windows-close" type="button" class="icon"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M6 6l12 12M18 6 6 18"/></svg></button></div>
                <label class="windows-only"><input id="windows-only" type="checkbox"><span><span id="windows-only-text"></span><small id="windows-only-hint"></small></span></label>
                <div id="windows-list" class="windows-list"></div>
            </div>
        </div>
        <textarea id="sink" autocapitalize="off" autocomplete="off" autocorrect="off" spellcheck="false" aria-hidden="true"></textarea>
        <script>
        (() => {
            const text = JSON.parse(document.body.dataset.text);
            // A word of this page that a host program's own texts may not have yet (MatDesk brings its own): German or English by the page's language.
            const german = (document.documentElement.lang || '').toLowerCase().startsWith('de');
            const say = (key, de, en) => text[key] || (german ? de : en);
            const server = document.body.dataset.server;
            // "agent" (the desktop of an agent's machine) or "display" (RDP/VNC through Matgate's own engine).
            const kind = document.body.dataset.kind || 'agent';
            const base = document.body.dataset.base || '/api/agent/' + server;
            // What the remote clipboard takes: pictures as PNG (agent), as a Windows bitmap (RDP) or not at all (VNC).
            let clipImage = 'png';
            let clipFiles = true;
            let canSound = true;
            const params = new URLSearchParams(location.search);
            const $ = id => document.getElementById(id);
            const stage = $('stage');
            const frameBox = $('frame');
            const canvas = $('screen');
            const context = canvas.getContext('2d', { alpha: false, desynchronized: true });
            const pointerImage = $('pointer');
            const sink = $('sink');
            const statusLine = $('status');
            const statsLine = $('stats');
            const notice = $('notice');
            const noticeText = $('notice-text');
            const noticeAction = $('notice-action');
            const noticeAction2 = $('notice-action-2');
            const toast = $('toast');
            const coarse = matchMedia('(pointer: coarse)').matches;
            const isMac = /Mac|iPhone|iPad/.test(navigator.platform || '');
            window.__screen = { debug: [], frames: 0, audio: 0, clipboard: [], downloads: [] };
            // Inside Matgate's shell (a page tab): no bar here, the session toolbar there steers this page.
            const embedded = (() => {
                try {
                    return !!(window.parent && window.parent !== window && window.parent.MatgateShowAgent);
                }
                catch {
                    return false;
                }
            })();
            document.body.classList.toggle('embedded', embedded);
            document.body.classList.toggle('in-shell', embedded);
            if (embedded) {
                // Inside the shell the key bar wears the application's colours, whatever theme the user chose.
                try {
                    const colours = getComputedStyle(window.parent.document.documentElement);
                    [['--kb-panel', '--panel'], ['--kb-key', '--surface-2'], ['--kb-line', '--line'], ['--kb-text', '--text'], ['--kb-accent', '--accent'], ['--kb-on', '--bg']].forEach(([own, from]) => {
                        const value = colours.getPropertyValue(from).trim();
                        if (value) {
                            document.documentElement.style.setProperty(own, value);
                        }
                    });
                }
                catch {
                    // The page's own colours stay.
                }
            }
            const notifyShell = () => {
                try {
                    window.parent !== window && window.parent.MatgateScreenChanged && window.parent.MatgateScreenChanged();
                }
                catch {
                }
            };
            const notifyStats = () => {
                try {
                    window.parent !== window && window.parent.MatgateScreenStats && window.parent.MatgateScreenStats();
                }
                catch {
                }
            };

            const setStatus = (value, bad) => {
                statusLine.textContent = value || '';
                statusLine.classList.toggle('bad', !!bad);
                notifyStats();
            };
            const showNotice = (message, action, onAction, action2, onAction2) => {
                noticeText.textContent = message;
                notice.classList.remove('hidden');
                noticeAction.classList.toggle('hidden', !action);
                noticeAction.textContent = action || '';
                noticeAction.onclick = onAction || null;
                noticeAction2.classList.toggle('hidden', !action2);
                noticeAction2.textContent = action2 || '';
                noticeAction2.onclick = onAction2 || null;
            };
            const hideNotice = () => notice.classList.add('hidden');
            // What an agent says in English that this page can say in the viewer's language: the Mac's permissions.
            const knownError = message => {
                const said = typeof message === 'string' ? message : '';
                return said.startsWith('macOS does not let the agent see the screen') || said.startsWith('macOS does not let the agent record the screen') ? text.macScreen
                    : said.startsWith('Nobody is signed in at this Mac') ? text.macNobody
                    : '';
            };
            let inputBlocked = false;
            let inputNoticeShown = false;

            // ---- the agent's own icon: back to its overview in the shell -----------------------------------
            const homeButton = $('home');
            homeButton.title = text.overview;
            homeButton.setAttribute('aria-label', text.overview);
            if (kind !== 'agent' || !(window.parent && window.parent !== window && window.parent.MatgateShowAgent)) {
                homeButton.classList.add('hidden');
            }
            homeButton.addEventListener('click', () => window.parent.MatgateShowAgent(server));

            if (!('VideoDecoder' in window)) {
                showNotice(text.noDecoder);
                return;
            }

            // ---- the wire: [4 bytes header length][JSON header][payload], as between Matgate and the agent --
            const encoder = new TextEncoder();
            const decoder = new TextDecoder();
            const encodeFrame = (op, data, payload) => {
                const header = encoder.encode(JSON.stringify({ kind: 'evt', op, data }));
                const body = payload ? new Uint8Array(payload) : new Uint8Array(0);
                const message = new Uint8Array(4 + header.length + body.length);
                new DataView(message.buffer).setInt32(0, header.length);
                message.set(header, 4);
                message.set(body, 4 + header.length);
                return message;
            };
            const decodeFrame = buffer => {
                const length = new DataView(buffer).getInt32(0);
                const header = JSON.parse(decoder.decode(new Uint8Array(buffer, 4, length)));
                header.payload = new Uint8Array(buffer, 4 + length);
                header.data = header.data || {};
                return header;
            };

            let socket = null;
            let session = '';
            let sessionOver = false;
            let ended = false;
            let retry = 0;
            let retryTimer = 0;
            // Files picked while the connection was away (on a phone the file picker puts the page in the
            // background, and the connection may not survive that): they go in once the session is back.
            let waitingFiles = null;
            // The mode of a desk session (desk.mode from the server): "view" lets only what leaves the machine as it is go out - the host and the server drop the rest as well, this is
            // only so that nothing is sent for nothing. "" = a connection without modes.
            const wantedMode = params.get('mode') === 'view' ? 'view' : params.get('mode') === 'control' ? 'control' : '';
            let deskMode = '';
            let deskAsking = false;
            let deskMessageTimer = 0;
            const viewSends = new Set(['screen.ack', 'screen.key', 'screen.config', 'screen.audio', 'screen.windows', 'desk.requestControl', 'desk.offerPermanent']);
            // While the customer is asked about permanent access (desk.permanent asked, granted or registered) the host drops all input of the viewer, whatever the mode is (step 11 B,
            // DeskPermanentHost.InputPaused): nothing is sent for nothing, and the page says so. The mode itself stays as it is - once the offer is over the viewer is in it again.
            let inputPaused = false;
            // The viewer sits at the PC it shows (screen.self): no input until the person says "Trotzdem steuern" - every move of this mouse would move the very pointer it is.
            let selfLocked = false;
            const send = (op, data, payload) => {
                if ((deskMode === 'view' || inputPaused || selfLocked) && !viewSends.has(op)) {
                    return;
                }
                if (socket && socket.readyState === WebSocket.OPEN) {
                    socket.send(encodeFrame(op, data || {}, payload));
                }
            };

            // ---- what is shown: the monitor's size (for input) and the video's size (for the canvas) ------
            const remote = { width: 0, height: 0 };
            // Whether the machine takes the size of this window (RDP, most VNC servers). A Mac does not: Matgate makes
            // its picture smaller instead, to what this window shows of it - told by viewSize below.
            let resizable = true;
            let zoom = 1;
            let panX = 0;
            let panY = 0;
            // How much of the page's bottom the device's keyboard covers, in CSS pixels: told by the shell
            // (an embedded page cannot see the keyboard) or measured by the page itself.
            let keyboardInset = 0;
            // An option: the machine's resolution follows the room the keyboard leaves. Without it the picture
            // keeps its size and the keyboard only takes part of the view - the rest is reached by moving it.
            let keyboardResize = localStorage.getItem('matgate.screen.keyboard.resize') === '1';
            const keepsSize = () => keyboardInset > 0 && !(keyboardResize && resolution === 'auto');
            // The picture area as it is without the keyboard. With the keyboard up it loses more than the
            // keyboard's height - the key bar comes along -, so the size to keep is remembered, not computed.
            let rest = { width: 0, height: 0 };
            const restHeight = box => {
                if (keyboardInset === 0) {
                    rest = { width: box.width, height: box.height };
                    return box.height;
                }
                return rest.height && Math.abs(rest.width - box.width) < 1 ? rest.height : box.height + keyboardInset;
            };
            // The device pixels the whole picture covers at this zoom. A machine that cannot take the size of this
            // window gets its picture made that small in Matgate - every pixel more would be encoded, sent and thrown
            // away here. Zoomed in, the picture comes larger, up to the machine's own size.
            const viewSize = () => {
                const box = stage.getBoundingClientRect();
                const ratio = window.devicePixelRatio || 1;
                const height = keepsSize() ? restHeight(box) : box.height;
                return { viewWidth: Math.round(box.width * ratio * zoom), viewHeight: Math.round(height * ratio * zoom) };
            };
            let sentView = { viewWidth: 0, viewHeight: 0 };
            let viewTimer = 0;
            const viewChanged = () => {
                if (kind !== 'display' || resizable) {
                    return;
                }
                window.clearTimeout(viewTimer);
                viewTimer = window.setTimeout(() => {
                    const now = viewSize();
                    if (session && (Math.abs(now.viewWidth - sentView.viewWidth) > 24 || Math.abs(now.viewHeight - sentView.viewHeight) > 24)) {
                        sentView = now;
                        send('screen.config', now);
                    }
                }, 400);
            };
            const layout = () => {
                const width = canvas.width;
                const height = canvas.height;
                const box = stage.getBoundingClientRect();
                const full = restHeight(box);
                const fit = Math.min(box.width / width, (keepsSize() ? full : box.height) / height) || 1;
                const shownWidth = width * fit;
                const shownHeight = height * fit;
                frameBox.style.width = shownWidth + 'px';
                frameBox.style.height = shownHeight + 'px';
                const scaledWidth = shownWidth * zoom;
                const scaledHeight = shownHeight * zoom;
                // Centred while it fits, otherwise moved by the pan within its edges.
                const left = scaledWidth <= box.width ? (box.width - scaledWidth) / 2 : Math.min(0, Math.max(box.width - scaledWidth, panX));
                const top = scaledHeight <= box.height ? (box.height - scaledHeight) / 2 : Math.min(0, Math.max(box.height - scaledHeight, panY));
                panX = left;
                panY = top;
                frameBox.style.transform = `translate(${left}px, ${top}px) scale(${zoom})`;
                placePointer();
                viewChanged();
            };
            new ResizeObserver(layout).observe(stage);

            // ---- video --------------------------------------------------------------------------------------
            let video = null;
            let configured = '';
            let pending = [];
            let lastKeyRequest = 0;
            let shown = false;
            const requestKey = () => {
                const now = performance.now();
                if (now - lastKeyRequest > 400) {
                    lastKeyRequest = now;
                    send('screen.key', {});
                }
            };
            // The codec string from the stream's own SPS (profile, constraints, level).
            const codecOf = bytes => {
                for (let i = 0; i + 7 < bytes.length; i++) {
                    if (bytes[i] === 0 && bytes[i + 1] === 0 && bytes[i + 2] === 1 && (bytes[i + 3] & 0x1f) === 7) {
                        const hex = value => value.toString(16).padStart(2, '0');
                        return 'avc1.' + hex(bytes[i + 4]) + hex(bytes[i + 5]) + hex(bytes[i + 6]);
                    }
                }
                return 'avc1.42e01f';
            };
            const resetVideo = () => {
                try {
                    video && video.state !== 'closed' && video.close();
                }
                catch {
                }
                video = null;
                configured = '';
                if (pending.length) {
                    send('screen.ack', { seq: pending[pending.length - 1] });
                }
                pending = [];
                requestKey();
            };
            // The size the machine encoded (screen.monitor videoWidth/videoHeight, screen.video width/height): a decoder that reports more (an encoder that rounds the height up
            // to whole blocks of 16 without saying so) would stretch the picture against the mouse - the canvas keeps to the encoded size and leaves the rest out.
            let videoSize = { width: 0, height: 0 };
            const createVideo = () => new VideoDecoder({
                output: picture => {
                    const width = videoSize.width > 0 ? Math.min(picture.displayWidth, videoSize.width) : picture.displayWidth;
                    const height = videoSize.height > 0 ? Math.min(picture.displayHeight, videoSize.height) : picture.displayHeight;
                    if (canvas.width !== width || canvas.height !== height) {
                        canvas.width = width;
                        canvas.height = height;
                        layout();
                    }
                    context.drawImage(picture, 0, 0);
                    picture.close();
                    const sequence = pending.shift();
                    if (sequence) {
                        send('screen.ack', { seq: sequence });
                    }
                    window.__screen.frames++;
                    if (!shown) {
                        shown = true;
                        hideNotice();
                        // The picture is there: now (once) why mouse and keys do nothing on this Mac.
                        if (inputBlocked && !inputNoticeShown) {
                            inputNoticeShown = true;
                            showNotice(text.noInput, text.gotIt, hideNotice);
                        }
                    }
                },
                error: () => resetVideo(),
            });
            // A software decoder hands a picture over as soon as it is decoded, where a hardware one often
            // holds one or two back. So the fastest response decodes in software - where the browser says it
            // can: that is asked once for every codec, before it is needed, and the next key frame takes it.
            const softwareDecoding = new Map();
            const preferSoftware = codec => {
                if (!fastResponse() || typeof VideoDecoder.isConfigSupported !== 'function') {
                    return false;
                }
                if (!softwareDecoding.has(codec)) {
                    softwareDecoding.set(codec, false);
                    VideoDecoder.isConfigSupported({ codec, hardwareAcceleration: 'prefer-software', optimizeForLatency: true })
                        .then(answer => {
                            const supported = !!(answer && answer.supported);
                            softwareDecoding.set(codec, supported);
                            if (supported && fastResponse()) {
                                // Asked for now, not held back like a key frame asked for again and again.
                                lastKeyRequest = performance.now();
                                send('screen.key', {});
                            }
                        })
                        .catch(() => {
                        });
                }
                return softwareDecoding.get(codec) === true;
            };
            const onVideo = (data, bytes) => {
                if (!video || video.state === 'closed') {
                    video = createVideo();
                    configured = '';
                }
                if (data.key) {
                    if (data.width > 0 && data.height > 0) {
                        videoSize = { width: data.width, height: data.height };
                    }
                    const codec = codecOf(bytes);
                    const software = preferSoftware(codec);
                    const wanted = codec + ':' + data.width + 'x' + data.height + (software ? ':software' : '');
                    if (wanted !== configured) {
                        const config = { codec, codedWidth: data.width, codedHeight: data.height, optimizeForLatency: true };
                        if (software) {
                            config.hardwareAcceleration = 'prefer-software';
                        }
                        video.configure(config);
                        configured = wanted;
                    }
                }
                else if (!configured) {
                    send('screen.ack', { seq: data.seq });
                    requestKey();
                    return;
                }
                pending.push(data.seq);
                try {
                    video.decode(new EncodedVideoChunk({ type: data.key ? 'key' : 'delta', timestamp: data.seq * 33333, data: bytes }));
                }
                catch {
                    resetVideo();
                }
            };

            // ---- the mouse pointer: the machine's own cursor shape, shown by the browser ------------------
            let pointerUrl = '';
            let pointerHot = { x: 0, y: 0 };
            let pointerAt = { x: 0, y: 0, visible: false };
            let touchMode = coarse;
            // The pointer mode of the shell, shared with RDP sessions: "touchpad" = the screen is one large
            // trackpad (a finger moves the cursor from where it is, a tap clicks there), "direct" = a tap
            // clicks where the finger is. Phones start with the touchpad, tablets with direct touch.
            const pointerModeKey = 'matgate.pointer.mode.v2';
            let pointerMode = (() => {
                try {
                    const stored = localStorage.getItem(pointerModeKey);
                    if (stored === 'touchpad' || stored === 'direct') {
                        return stored;
                    }
                }
                catch {
                }
                return coarse && Math.min(window.screen.width || 0, window.screen.height || 0) < 640 ? 'touchpad' : 'direct';
            })();
            // Where the machine's pointer is, in its pixels - the touchpad moves it on from there.
            let cursor = null;
            // A remote desktop moved its pointer by itself (screen.pointer server): drawn as a picture until this mouse moves again - a page cannot move the mouse.
            let serverPointer = false;
            const plainArrow = 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="12" height="19" viewBox="0 0 12 19"><path d="M0.5 0.5v16l4-4 3 6 2-1-3-6h5.5z" fill="#fff" stroke="#000"/></svg>');
            const placePointer = () => {
                const show = (touchMode || serverPointer) && pointerAt.visible && (pointerUrl || serverPointer) && remote.width;
                pointerImage.classList.toggle('hidden', !show);
                if (show && !pointerUrl && pointerImage.getAttribute('src') !== plainArrow) {
                    pointerImage.src = plainArrow;
                }
                if (show) {
                    const scale = parseFloat(frameBox.style.width) / remote.width;
                    pointerImage.style.transform = `translate(${pointerAt.x * scale - pointerHot.x}px, ${pointerAt.y * scale - pointerHot.y}px)`;
                }
            };
            let cursorSerial = 0;
            const onCursor = async (data, bytes) => {
                const serial = ++cursorSerial;
                let blob = null;
                if (data.format === 'rgba' && data.width > 0 && data.height > 0 && bytes.length >= data.width * data.height * 4) {
                    const shape = document.createElement('canvas');
                    shape.width = data.width;
                    shape.height = data.height;
                    shape.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(bytes.subarray(0, data.width * data.height * 4)), data.width, data.height), 0, 0);
                    blob = await new Promise(resolve => shape.toBlob(resolve, 'image/png'));
                }
                else if (data.format !== 'default') {
                    blob = new Blob([bytes], { type: 'image/png' });
                }
                if (serial !== cursorSerial) {
                    return;
                }
                if (pointerUrl) {
                    URL.revokeObjectURL(pointerUrl);
                }
                pointerUrl = blob ? URL.createObjectURL(blob) : '';
                pointerHot = { x: data.x || 0, y: data.y || 0 };
                if (pointerUrl) {
                    pointerImage.src = pointerUrl;
                }
                else {
                    pointerImage.removeAttribute('src');
                }
                updateCursor();
            };
            const updateCursor = () => {
                canvas.style.cursor = !pointerAt.visible || serverPointer ? 'none' : pointerUrl ? `url(${pointerUrl}) ${pointerHot.x} ${pointerHot.y}, default` : 'default';
                placePointer();
            };

            // ---- signing in: the remote desktop wants credentials the connection did not bring ------------
            const auth = $('auth');
            const authFields = { username: $('auth-user'), password: $('auth-password'), domain: $('auth-domain') };
            $('auth-title').textContent = text.authTitle;
            $('auth-failed').textContent = text.authFailed;
            $('auth-user-row').firstElementChild.textContent = text.username;
            $('auth-password-row').firstElementChild.textContent = text.password;
            $('auth-domain-row').firstElementChild.textContent = text.domain;
            $('auth-ok').textContent = text.signIn;
            $('auth-cancel').textContent = text.cancel;
            const hideAuth = () => auth.classList.add('hidden');
            const askCredentials = data => {
                const need = data.need || ['password'];
                $('auth-user-row').classList.toggle('hidden', !need.includes('username'));
                $('auth-domain-row').classList.toggle('hidden', !need.includes('domain'));
                $('auth-failed').classList.toggle('hidden', !data.failed);
                authFields.username.value = data.username || '';
                authFields.domain.value = data.domain || '';
                authFields.password.value = '';
                hideNotice();
                auth.classList.remove('hidden');
                (need.includes('username') && !authFields.username.value ? authFields.username : authFields.password).focus();
                window.__screen.auth = (window.__screen.auth || 0) + 1;
            };
            $('auth-form').addEventListener('submit', event => {
                event.preventDefault();
                send('screen.auth', { username: authFields.username.value, password: authFields.password.value, domain: authFields.domain.value });
                authFields.password.value = '';
                hideAuth();
                showNotice(text.connecting);
            });
            $('auth-cancel').addEventListener('click', () => {
                send('screen.auth', { cancel: true });
                hideAuth();
            });

            // ---- connecting -----------------------------------------------------------------------------
            const monitorSelect = $('monitor');
            const resolutionSelect = $('resolution');
            const qualitySelect = $('quality');
            // The picture quality. This device remembers it for every connection of its own - a computer on
            // the office network and a phone on the road want different ones -, and a connection opened for
            // the first time starts with the last one chosen. Unless the settings fix one for every new
            // session on every device: then a choice here is for the running session only. The fastest
            // response is one of Matgate's own engine (RDP, VNC); an agent does not know it.
            const qualityKey = 'matgate.screen.quality.' + server;
            const qualityFixed = document.body.dataset.qualityDefault || '';
            const qualityOptions = [
                ['auto', text.qualityHigh, text.qualityHighTitle, text.qualityHighHint],
                ['medium', text.qualityMedium, text.qualityMediumTitle, text.qualityMediumHint],
                ['low', text.qualityLow, text.qualityLowTitle, text.qualityLowHint],
                ...(kind === 'display' ? [['fast', text.qualityFast, text.qualityFastTitle, text.qualityFastHint]] : []),
            ];
            const qualityOffered = value => qualityOptions.some(([option]) => option === value);
            const storedQuality = localStorage.getItem(qualityKey) || localStorage.getItem('matgate.screen.quality') || 'auto';
            const quality = qualityFixed
                ? (qualityOffered(qualityFixed) ? qualityFixed : 'auto')
                : (qualityOffered(storedQuality) ? storedQuality : 'auto');
            qualityOptions.forEach(([value, label, title, hint]) => {
                const option = new Option(label, value, false, value === quality);
                // The two lines of its card in the shell's display dialog.
                option.dataset.title = title || '';
                option.dataset.hint = hint || '';
                qualitySelect.add(option);
            });
            qualitySelect.title = text.quality;
            // Every picture as soon as it can be had, in fewer colours. What this page does for it - sound,
            // the mouse, the decoder - follows a change at once, the colours come with the next connection.
            const fastResponse = () => qualitySelect.value === 'fast';
            qualitySelect.addEventListener('change', () => {
                if (!qualityFixed) {
                    localStorage.setItem(qualityKey, qualitySelect.value);
                    localStorage.setItem('matgate.screen.quality', qualitySelect.value);
                }
                send('screen.config', { quality: qualitySelect.value });
                followSound();
                offerColours();
            });
            // The machine's resolution: adapted to this window (as RDP does), as the machine has it, or a mode of its own.
            // An agent's PC keeps its resolution unless the person chooses otherwise: "An Fenster anpassen" only scales the picture there ("native"), and changing the PC's own
            // resolution to the window ("auto") is a choice of its own. A remote desktop or VNC session of Matgate's engine (a session of its own) still fits itself to the window.
            // The key has a "v2": before, "auto" was the default for agents too, and a stored "auto" from then was no choice - for an agent only a mode chosen by hand is taken over.
            const resolutionKey = 'matgate.screen.resolution.v2.' + server;
            const resolutionDefault = kind === 'agent' ? 'native' : 'auto';
            let resolution = (() => {
                const stored = localStorage.getItem(resolutionKey);
                if (stored) {
                    return stored;
                }
                const before = localStorage.getItem('matgate.screen.resolution.' + server);
                if (kind !== 'agent') {
                    return before || 'auto';
                }
                return before && before !== 'auto' ? before : 'native';
            })();
            const fillResolutions = (modes, current) => {
                const fixed = kind === 'agent'
                    ? [['native', say('resolutionFitPicture', 'An Fenster anpassen', 'Fit to window')], ['auto', say('resolutionPc', 'Auflösung des PCs anpassen', 'Adapt the PC\'s resolution')]]
                    : [['auto', text.resolutionAuto], ['native', text.resolutionNative]];
                const options = [...fixed, ...(modes || []).map(mode => [mode, mode.replace('x', ' × ')])];
                resolutionSelect.replaceChildren(...options.map(([value, label]) => new Option(label, value, false, value === current)));
                if (![...resolutionSelect.options].some(option => option.value === current)) {
                    resolutionSelect.value = resolutionDefault;
                }
            };
            fillResolutions([], resolution);
            resolutionSelect.title = text.resolution;
            // "Fit to window" has a scale: at 100 % one pixel of the machine is one of this page, at 50 % the
            // machine's screen is twice as large as the window and shown at half size (more fits), at 150 % it
            // is smaller and shown enlarged (everything bigger). Nobody has to know a resolution for that.
            const scaleKey = 'matgate.screen.scale.' + server;
            const defaultScale = () => {
                // What this connection had as a Guacamole session ("fit 50 %").
                try {
                    const before = /^fit(\d+)?$/.exec((JSON.parse(localStorage.getItem('matgate.display.res.v3') || '{}') || {})[server] || '');
                    if (before) {
                        return Number(before[1] || 100);
                    }
                }
                catch {
                }
                // A phone's screen at one to one is a very small desktop; a computer shows the machine's pixels as its own.
                return coarse ? (Math.min(window.innerWidth, window.innerHeight) < 600 ? 50 : 100) : Math.round(100 / (window.devicePixelRatio || 1));
            };
            const clampScale = value => Math.min(300, Math.max(25, Math.round(Number(value) || 100)));
            let scale = clampScale(localStorage.getItem(scaleKey) || defaultScale());
            // The picture area in the machine's pixels: what "fit to window" asks the machine for. The room the
            // keyboard takes still counts, unless the resolution is to follow the keyboard.
            const fitSize = () => {
                const box = stage.getBoundingClientRect();
                const factor = scale / 100;
                const full = restHeight(box);
                const height = keyboardInset > 0 && !keyboardResize ? full : box.height;
                return { fitWidth: Math.round(box.width / factor), fitHeight: Math.round(height / factor) };
            };
            let sentFit = { fitWidth: 0, fitHeight: 0 };
            // `user`: the size comes from the person (a resolution or scale chosen, the window resized by hand) - the machine follows it at once (ScreenFrames.FitUser).
            const sendResolution = user => {
                sentFit = fitSize();
                send('screen.config', { resolution, ...sentFit, fitUser: !!user });
                window.__screen.lastFit = { ...sentFit, user: !!user, resolution };
            };
            resolutionSelect.addEventListener('change', () => {
                resolution = resolutionSelect.value;
                localStorage.setItem(resolutionKey, resolution);
                sendResolution(true);
            });
            // A picture area that changes because this device's own screen changed (its resolution - when it is the PC shown, by the very change the machine just made), or right
            // after the machine's resolution changed, is not the person's doing: "auto" does not follow it (it would chase itself down to 800 x 600).
            // Only a picture area that changed with the browser window itself (its size, with this device's screen as it was; or the window moved to another screen of this device)
            // is the person's (fitUser): anything else - a bar that came or went, the keyboard - goes out without, and the machine's own guard (hold-off, one shrink) decides.
            let fitTimer = 0;
            let fitRecheck = 0;
            let monitorChangedAt = -Infinity;
            let displaySize = screen.width + 'x' + screen.height;
            const windowSize = () => window.outerWidth + 'x' + window.outerHeight;
            const windowPlace = () => window.screenX + ',' + window.screenY;
            let outerSize = windowSize();
            let outerPlace = windowPlace();
            let selfSeen = false;
            const fitWanted = now => resolution === 'auto' && session && !selfSeen
                && (Math.abs(now.fitWidth - sentFit.fitWidth) > 16 || Math.abs(now.fitHeight - sentFit.fitHeight) > 16);
            const fitSkipped = () => window.__screen.fitSkipped = (window.__screen.fitSkipped || 0) + 1;
            new ResizeObserver(() => {
                window.clearTimeout(fitTimer);
                fitTimer = window.setTimeout(() => {
                    window.clearTimeout(fitRecheck);
                    const now = fitSize();
                    const display = screen.width + 'x' + screen.height;
                    const displayChanged = display !== displaySize;
                    displaySize = display;
                    const outer = windowSize();
                    const place = windowPlace();
                    const resized = outer !== outerSize;
                    const moved = place !== outerPlace;
                    outerSize = outer;
                    outerPlace = place;
                    if (!fitWanted(now)) {
                        return;
                    }
                    if (kind === 'agent' && performance.now() - monitorChangedAt < 3000) {
                        fitSkipped();
                        return;
                    }
                    if (kind === 'agent' && displayChanged) {
                        // This device's screen changed: the machine's own change (this is the PC shown), or the window went to another screen of this device and was made
                        // to fit there. Looked at once more when things have settled - the machine's change has said itself by then (screen.monitor), the person's has not.
                        fitSkipped();
                        const skippedAt = performance.now();
                        fitRecheck = window.setTimeout(() => {
                            const again = fitSize();
                            if (fitWanted(again) && monitorChangedAt < skippedAt - 3000 && displaySize === display
                                && Math.abs(again.fitWidth - now.fitWidth) <= 16 && Math.abs(again.fitHeight - now.fitHeight) <= 16) {
                                sendResolution(moved);
                            }
                        }, 1200);
                        return;
                    }
                    sendResolution(resized || moved);
                }, 700);
            }).observe(stage);
            // The monitor: the primary one unless the person chose one here (kept per connection; "v2": before, every monitor shown was stored, chosen or not).
            const monitorKey = 'matgate.screen.monitor.v2.' + server;
            const monitorNext = $('monitor-next');
            let monitorList = [];
            monitorSelect.title = text.monitor;
            monitorNext.title = say('monitorNext', 'Nächster Bildschirm (Strg+Alt+Umschalt+→)', 'Next monitor (Ctrl+Alt+Shift+→)');
            monitorNext.setAttribute('aria-label', monitorNext.title);
            const chooseMonitor = value => {
                localStorage.setItem(monitorKey, String(value));
                monitorSelect.value = String(value);
                send('screen.config', { monitor: Number(value) });
            };
            const fillMonitors = (list, current) => {
                monitorList = list || [];
                monitorSelect.replaceChildren(...monitorList.map(item => new Option(
                    `${item.index + 1}: ${item.width}×${item.height}` + (item.primary ? ' · ' + say('monitorPrimary', 'Hauptbildschirm', 'main') : ''),
                    item.index, false, item.index === current)));
                const several = monitorList.length > 1;
                monitorSelect.classList.toggle('hidden', !several);
                monitorNext.classList.toggle('hidden', !several);
                window.__screen.monitors = monitorList.map(item => item.index);
            };
            const nextMonitor = step => {
                if (monitorList.length < 2) {
                    return;
                }
                const at = Math.max(0, monitorList.findIndex(item => String(item.index) === monitorSelect.value));
                chooseMonitor(monitorList[(at + step + monitorList.length) % monitorList.length].index);
            };
            monitorSelect.addEventListener('change', () => chooseMonitor(monitorSelect.value));
            monitorNext.addEventListener('click', () => nextMonitor(1));

            // The viewer sits at the PC it shows: the machine looks for this mark among the titles of its windows (ScreenFrames.SelfMark) - in this page's title, and in the title
            // of the page around it where this page may write there (Matgate's shell). It goes again with the next session and when the page goes.
            const selfMark = kind === 'agent' ? 'mg' + Array.from(crypto.getRandomValues(new Uint8Array(8)), value => (value % 36).toString(36)).join('') : '';
            window.__screen.selfMark = selfMark;
            const titled = () => {
                const documents = [document];
                try {
                    if (window.top !== window && window.top.document) {
                        documents.push(window.top.document);
                    }
                }
                catch {
                    // Another origin around this page: only its own title.
                }
                return documents;
            };
            const markTitle = () => {
                if (selfMark) {
                    titled().filter(page => !page.title.includes(selfMark)).forEach(page => page.title = (page.title ? page.title + ' · ' : '') + selfMark);
                }
            };
            if (selfMark) {
                // A page around this one may set its title anew (the shell, switching tabs): the mark goes back in.
                window.setInterval(markTitle, 2000);
            }
            window.addEventListener('pagehide', () => {
                if (selfMark) {
                    titled().forEach(page => page.title = page.title.replace(' · ' + selfMark, '').replace(selfMark, ''));
                }
            });
            const selfBox = $('self-view');
            const selfControl = $('self-control');
            let selfOverride = false;
            // The monitor the viewer's window is on, as the machine last said in screen.self (screen.monitor does not know it), and the one shown instead of it - not stored as
            // a choice, but asked for again with the next session of this page (a new socket opens the primary one otherwise, which may be the viewer's own).
            let selfViewer = -1;
            let selfTarget = null;
            const setSelfLocked = on => {
                on = !!on;
                if (on === selfLocked) {
                    return;
                }
                if (on) {
                    // What this page holds is let go while it still can be said; then nothing more goes out.
                    releaseAll();
                }
                selfLocked = on;
                $('self-view-text').textContent = say('selfView', 'Sie sehen gerade den PC, an dem Sie sitzen – das Bild zeigt sich selbst. Auflösung und Steuerung sind deshalb aus.', 'You are looking at the PC you sit at – the picture shows itself. Resolution and control are off for that reason.');
                selfControl.textContent = say('selfControl', 'Trotzdem steuern', 'Control anyway');
                selfBox.classList.toggle('hidden', !on);
                document.body.classList.toggle('self-locked', on);
                window.__screen.selfLocked = on;
            };
            selfControl.addEventListener('click', () => {
                selfOverride = true;
                setSelfLocked(false);
                setStatus(say('selfControlled', 'Sie steuern den PC, an dem Sie sitzen.', 'You control the PC you sit at.'), true);
            });
            // Not chosen by the person: another monitor than the one this window is on, where there is one - looked at whenever the machine says which monitor it shows or
            // which there are (screen.self may come before screen.ready, when the list is not known yet). True when another one was asked for.
            const selfAway = current => {
                if (!selfSeen || localStorage.getItem(monitorKey) !== null || selfViewer < 0 || selfViewer !== current || monitorList.length < 2) {
                    return false;
                }
                const others = monitorList.filter(item => item.index !== selfViewer);
                const target = others.find(item => item.primary) || others[0];
                selfTarget = target.index;
                window.__screen.selfTarget = selfTarget;
                monitorSelect.value = String(target.index);
                send('screen.config', { monitor: target.index });
                return true;
            };
            const onSelf = data => {
                window.__screen.selfView = !!data.selfView;
                if (typeof data.viewerMonitor === 'number') {
                    selfViewer = data.viewerMonitor;
                    window.__screen.viewerMonitor = selfViewer;
                }
                if (!data.selfView) {
                    // Once seen, it stays so for this page: the window may only be behind another tab for a moment.
                    return;
                }
                selfSeen = true;
                if (!selfOverride) {
                    setSelfLocked(true);
                }
                if (typeof data.monitor === 'number') {
                    selfAway(data.monitor);
                }
            };

            // Before a session of its own is opened: is this connection open already - in another window, on
            // another device, or left running when the app was closed? A second RDP sign-in of the same user makes
            // Windows throw the first one out or ask which session to keep. What comes back is the session to
            // connect to: the page's own (`own`) while it still runs, one that is running already, or '' for a new one.
            let connectAttempt = 0;
            const pickOpenSession = async own => {
                if (params.get('fresh') === '1') {
                    // Asked for a second session on purpose (Ctrl or middle click).
                    params.delete('fresh');
                    return own;
                }

                let running = [];
                try {
                    const response = await fetch(base + '/open-sessions', { credentials: 'same-origin' });
                    if (response.ok) {
                        running = (await response.json()).sessions || [];
                    }
                }
                catch {
                    // No answer: as before, its own or a new one.
                }

                if (own && running.some(entry => entry.session === own)) {
                    return own;
                }

                let shownHere = [];
                try {
                    if (window.parent !== window && typeof window.parent.MatgateShellSessions === 'function') {
                        shownHere = window.parent.MatgateShellSessions(window) || [];
                    }
                }
                catch {
                }

                const others = running.filter(entry => !shownHere.includes(entry.session));
                if (others.length === 0) {
                    return own;
                }

                // Restored after the app was started anew, and its session is gone - but exactly one other is
                // waiting with nobody looking: that is where it was left. It goes on there, without asking.
                const waiting = others.filter(entry => !entry.watched);
                if (own && others.length === 1 && waiting.length === 1) {
                    return waiting[0].session;
                }

                const latest = others[0];
                let time = '';
                try {
                    time = new Date(latest.since).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
                }
                catch {
                }

                setStatus('');
                return await new Promise(resolve => {
                    showNotice(
                        (latest.watched ? text.openWatched : text.openWaiting).replace('{time}', time),
                        text.bringHere, () => resolve(latest.session),
                        text.newSession, () => resolve(''));
                });
            };

            // RDP asks for its colours (and for a desktop without wallpaper and animations in the fastest
            // response) when it connects. Switching into the fastest response or out of it on a running session
            // changes the pictures at once and the colours with the next connection: the page says so and offers
            // that connection now. VNC and agents keep their colours.
            let qualityColours = false;
            let fewerColours = false;
            const offerColours = () => {
                const ours = !notice.classList.contains('hidden') && noticeText.textContent === text.qualityReconnect;
                if (qualityColours && !ended && socket && socket.readyState === WebSocket.OPEN && fastResponse() !== fewerColours) {
                    showNotice(text.qualityReconnect, text.reconnectNow, reconnectForColours, text.later, hideNotice);
                }
                else if (ours) {
                    hideNotice();
                }
            };
            // The session ends now, not when its time to wait for a viewer runs out, and a new one is made with
            // the quality chosen now. Ended through the address a closed tab ends its session with.
            const reconnectForColours = async () => {
                hideNotice();
                const before = session;
                const old = socket;
                socket = null;
                window.clearTimeout(retryTimer);
                if (old) {
                    // Its end is no connection lost: the next one is made right here.
                    old.onclose = null;
                    old.onmessage = null;
                    try {
                        old.close();
                    }
                    catch {
                    }
                }
                statsLine.textContent = '';
                releaseAll();
                stopSound(false);
                try {
                    await fetch('/api/kept-sessions/end?session=' + encodeURIComponent(before), {
                        method: 'POST',
                        credentials: 'same-origin',
                        headers: { 'X-Matgate-Csrf': document.body.dataset.csrf || '' },
                    });
                }
                catch {
                    // Then it ends when its time runs out.
                }
                sessionOver = true;
                // A new session on purpose: no question whether to take one that runs already.
                params.set('fresh', '1');
                connect();
            };

            const connect = async () => {
                window.clearTimeout(retryTimer);
                hideAuth();
                ended = false;
                shown = false;
                resetVideo();
                pending = [];
                showNotice(text.connecting);
                setStatus(text.connecting);
                // The session keeps its id as long as it lives - it is part of the address, so a reload, a
                // network that came back or a tab restored elsewhere comes back to the SAME session where
                // Matgate kept it. A session that ended gets a new one.
                if (kind !== 'display') {
                    // An agent's screen is the machine's own desktop: there is nothing to come back to but
                    // the desktop itself, and every connection is a session of its own.
                    session = (crypto.randomUUID ? crypto.randomUUID() : '10000000-1000-4000-8000-100000000000'.replace(/[018]/g, c => (+c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> +c / 4).toString(16)));
                }
                else if (!session || sessionOver) {
                    const fromAddress = params.get('session') || '';
                    const own = !sessionOver && /^[A-Za-z0-9-]{8,64}$/.test(fromAddress) ? fromAddress : '';
                    sessionOver = false;
                    const attempt = ++connectAttempt;
                    const picked = await pickOpenSession(own);
                    if (attempt !== connectAttempt) {
                        // Asked again meanwhile (a click on the notice, a reload of the connection): that one goes on.
                        return;
                    }
                    showNotice(text.connecting);
                    session = picked || (crypto.randomUUID ? crypto.randomUUID() : '10000000-1000-4000-8000-100000000000'.replace(/[018]/g, c => (+c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> +c / 4).toString(16)));
                    params.set('session', session);
                    try {
                        history.replaceState(null, '', location.pathname + '?' + params.toString());
                        // The shell keeps the tab's address (and with it the session) - tell it the new one.
                        if (window.parent !== window && typeof window.parent.MatgateTabAddressChanged === 'function') {
                            window.parent.MatgateTabAddressChanged();
                        }
                    }
                    catch {
                    }
                }
                const scheme = location.protocol === 'https:' ? 'wss:' : 'ws:';
                const maxWidth = Math.max(1280, Math.round(Math.max(screen.width, screen.height) * (window.devicePixelRatio || 1)));
                sentFit = fitSize();
                sentView = viewSize();
                const query = new URLSearchParams({
                    session,
                    quality: qualitySelect.value,
                    maxWidth: String(Math.min(3840, maxWidth)),
                    resolution,
                    fitWidth: String(sentFit.fitWidth),
                    fitHeight: String(sentFit.fitHeight),
                    ...(kind === 'display' ? { viewWidth: String(sentView.viewWidth), viewHeight: String(sentView.viewHeight) } : {}),
                });
                // A monitor only when the person chose one; otherwise the machine shows its primary monitor.
                const chosenMonitor = localStorage.getItem(monitorKey);
                if (chosenMonitor !== null && /^[0-9]+$/.test(chosenMonitor)) {
                    query.set('monitor', chosenMonitor);
                }
                else if (selfTarget !== null) {
                    // The viewer sits at this PC: the monitor shown instead of its own, again.
                    query.set('monitor', String(selfTarget));
                }
                if (selfMark) {
                    markTitle();
                    query.set('selfMark', selfMark);
                }
                // The mode the page was opened with (/viewer/123456789?mode=view): a desk server takes it from the address of the socket ("view" = only watch, "control" = the default).
                if (wantedMode) {
                    query.set('mode', wantedMode);
                }
                socket = new WebSocket(`${scheme}//${location.host}${base}/screen-socket?${query}`);
                socket.binaryType = 'arraybuffer';
                socket.onmessage = event => {
                    if (typeof event.data === 'string') {
                        return;
                    }
                    const message = decodeFrame(event.data);
                    handle(message.op, message.data, message.payload);
                };
                socket.onclose = () => {
                    statsLine.textContent = '';
                    releaseAll();
                    // The pause ends with its socket. A new connection is told nothing of an installation that still runs (the server does not repeat the state), so the page cannot say it any more - the host goes on holding the input (a known limit).
                    permanentBusy = false;
                    setInputPaused(false);
                    showPermanent();
                    stopSound(false);
                    if (ended) {
                        return;
                    }
                    setStatus(text.lost, true);
                    showNotice(text.lost);
                    retry = Math.min(retry + 1, 6);
                    retryTimer = window.setTimeout(connect, 400 * retry * retry);
                };
            };

            const deskText = (key, fallback) => text[key] || fallback;
            const showDeskMode = (mode, reason) => {
                const badge = $('desk-mode');
                const request = $('desk-request');
                deskMode = mode === 'view' ? 'view' : mode === 'control' ? 'control' : '';
                badge.dataset.mode = deskMode;
                badge.textContent = deskMode === 'view' ? deskText('deskView', 'View only') : deskText('deskControl', 'Controlling');
                badge.classList.toggle('hidden', deskMode === '');
                if (deskMode !== 'view') {
                    deskAsking = false;
                }
                else if (reason && reason !== 'start') {
                    // An answer to the request (or the host taking control back): the viewer asks again.
                    deskAsking = false;
                }
                request.classList.toggle('hidden', deskMode !== 'view');
                request.disabled = deskAsking;
                request.textContent = deskAsking ? deskText('deskWaiting', 'Waiting for the other PC ...') : deskText('deskRequest', 'Request control');
                const words = {
                    granted: deskText('deskGranted', 'You control the PC now.'),
                    revoked: deskText('deskRevoked', 'The person at the PC took control back - you only watch now.'),
                    declined: deskText('deskDeclined', 'The person at the PC declined control.'),
                    timeout: deskText('deskTimeout', 'Nobody at the PC answered the request for control.'),
                    unsupported: deskText('deskUnsupported', 'This PC cannot be asked for control (an older program).'),
                    notallowed: deskText('deskNotAllowed', 'You may only watch this device.'),
                };
                if (reason && words[reason]) {
                    setStatus(words[reason], reason !== 'granted');
                    window.clearTimeout(deskMessageTimer);
                    deskMessageTimer = window.setTimeout(() => setStatus(''), 8000);
                }
                window.__screen.deskMode = deskMode;
                window.__screen.deskReason = reason || '';
            };

            // "Request control": the host asks the person at the machine (they may say no, or not answer: the answer comes as desk.mode).
            $('desk-request').addEventListener('click', () => {
                if (deskMode !== 'view' || deskAsking) {
                    return;
                }
                deskAsking = true;
                showDeskMode('view', '');
                send('desk.requestControl', {});
            });

            // Step 11 B, "Dauerhaften Zugriff anbieten" (docs/thixdesk-plan.md): in a running QuickDesk session the supporter offers that the PC stays reachable without asking. The person at the PC
            // decides in a dialog of their own; here only what became of the offer is shown (desk.permanent from the server). The host program of this page switches the button on once it knows
            // the session is a QuickDesk's and the server lists the feature quickdesk-unattended: window.__screen.allowPermanent(true). Without it the button stays away.
            let permanentAllowed = false;
            let permanentBusy = false;
            const permanentWords = {
                asked: () => deskText('permAsked', 'The question is on the customer\'s screen - waiting for the answer ...'),
                granted: () => deskText('permGranted', 'The customer agreed - permanent access is being set up on the PC ...'),
                registered: () => deskText('permRegistered', 'Permanent access is being installed ...'),
                done: () => deskText('permDone', 'Permanent access is set up. The PC is now in your devices.'),
                declined: () => deskText('permDeclined', 'The customer said no.'),
                timeout: () => deskText('permTimeout', 'Nobody at the PC answered.'),
            };
            const permanentFailures = {
                cancelled: 'permCancelled',
                install_failed: 'permFailed',
                session_ended: 'permEnded',
                off: 'permOff',
                limit: 'permLimit',
                not_allowed: 'permNotAllowed',
            };
            const permanentRefusals = {
                off: 'permOff',
                not_supported: 'permNotSupported',
                not_a_quickdesk: 'permNotQuick',
                host_unsupported: 'permHostUnsupported',
                no_pckey: 'permNoKey',
                not_allowed: 'permNotAllowed',
                limit: 'permLimit',
                pending: 'permPending',
                pause: 'permPause',
                too_many: 'permTooMany',
                not_accepted: 'permNotAccepted',
            };
            const permanentFallback = {
                permCancelled: 'The installation was not allowed at the PC (the question for administrator rights was cancelled). Nothing was left behind.',
                permFailed: 'The installation on the PC failed - nothing was left behind.',
                permEnded: 'The session ended before the installation was done.',
                permOff: 'Permanent access from QuickDesk is switched off on this server.',
                permLimit: 'This account has as many devices as it may.',
                permNotAllowed: 'Your account may not set up devices.',
                permNotSupported: 'This server does not set up devices.',
                permNotQuick: 'Only a QuickDesk session can be offered permanent access.',
                permHostUnsupported: 'This QuickDesk is too old to be asked.',
                permNoKey: 'This PC gives no machine id, so permanent access cannot be tied to it.',
                permPending: 'A question is open on the PC already.',
                permPause: 'The customer just said no - try again in a moment.',
                permTooMany: 'Too many offers - try again later.',
                permNotAccepted: 'The session is not open yet.',
            };
            const setInputPaused = (on) => {
                on = !!on;
                if (on === inputPaused) {
                    return;
                }
                if (on) {
                    // What the viewer holds is let go while it still can be said; then the input stops.
                    releaseAll();
                }
                inputPaused = on;
                const note = $('desk-paused');
                note.textContent = on ? deskText('permPaused', 'Input paused until the customer answers.') : '';
                note.classList.toggle('hidden', !on);
                document.body.classList.toggle('input-paused', on);
                window.__screen.inputPaused = on;
            };
            const showPermanent = () => {
                const button = $('desk-permanent');
                button.classList.toggle('hidden', !permanentAllowed);
                button.disabled = permanentBusy;
                button.textContent = permanentBusy ? deskText('permWaiting', 'Offer made ...') : deskText('permOffer', 'Offer permanent access');
            };
            window.__screen.allowPermanent = (on) => {
                permanentAllowed = !!on;
                showPermanent();
            };
            $('desk-permanent').addEventListener('click', () => {
                if (!permanentAllowed || permanentBusy) {
                    return;
                }
                permanentBusy = true;
                showPermanent();
                send('desk.offerPermanent', {});
            });
            const onPermanent = (data) => {
                const state = data.state || '';
                const reason = data.reason || '';
                let message = '';
                if (state === 'failed') {
                    const key = permanentFailures[reason] || 'permFailed';
                    message = deskText(key, permanentFallback[key]);
                }
                else if (state === 'refused') {
                    const key = permanentRefusals[reason] || 'permNotAllowed';
                    message = deskText(key, permanentFallback[key]);
                }
                else if (permanentWords[state]) {
                    message = permanentWords[state]();
                }
                // The offer is over for good (no, no answer, done, failed, refused): another may be made; it is still on its way while it is asked, granted or registered.
                permanentBusy = state === 'asked' || state === 'granted' || state === 'registered';
                setInputPaused(permanentBusy);
                showPermanent();
                window.__screen.permanent = { state, reason, deskId: data.deskId || '' };
                if (message) {
                    setStatus(message, state === 'declined' || state === 'timeout' || state === 'failed' || state === 'refused');
                    window.clearTimeout(deskMessageTimer);
                    if (!permanentBusy) {
                        deskMessageTimer = window.setTimeout(() => setStatus(''), 12000);
                    }
                }
            };

            const handle = (op, data, payload) => {
                switch (op) {
                    case 'desk.mode':
                        showDeskMode(data.mode, data.reason);
                        break;
                    case 'desk.permanent':
                        onPermanent(data);
                        break;
                    case 'screen.auth':
                        askCredentials(data);
                        break;
                    case 'screen.ready':
                        retry = 0;
                        // Whether this is a session that kept running (for the tests, and anyone who looks).
                        window.__screen.attached = !!data.attached;
                        hideAuth();
                        clipImage = data.clipImage || 'png';
                        clipFiles = data.clipFiles !== false;
                        canSound = data.audio !== false;
                        // Whether the colours of this connection follow the quality (RDP), and which it got.
                        qualityColours = !!data.qualityColours;
                        fewerColours = !!data.fewerColours;
                        // What the machine can take from this browser besides mouse and keyboard, and why not.
                        micAvailability = kind === 'agent' && typeof data.microphone === 'string' ? data.microphone : '';
                        padAvailability = kind === 'agent' && typeof data.gamepad === 'string' ? data.gamepad : '';
                        onDevicesKnown();
                        window.setTimeout(notifyShell, 0);
                        if (waitingFiles && clipFiles) {
                            const files = waitingFiles;
                            waitingFiles = null;
                            window.setTimeout(() => uploadFiles(files, 'files'), 300);
                        }
                        // A Mac that drops what the agent sends: the picture comes, mouse and keys do not.
                        inputBlocked = kind === 'agent' && data.input === 'blocked';
                        if (kind === 'agent') {
                            // Whether this agent knows its windows: it answers, or it does not.
                            send('screen.windows', {});
                        }
                        if (video) {
                            // A new helper on the machine (another Windows session): its pictures count from 1 again.
                            pending = [];
                            shown = false;
                            resetVideo();
                        }
                        setStatus(inputBlocked ? text.noInput : text.connected, inputBlocked);
                        remote.width = data.width;
                        remote.height = data.height;
                        fillMonitors(data.monitors, data.monitor);
                        if (selfMark) {
                            // Not every server passes the mark on when the screen opens (MatDesk's own viewer, for one): said once more on the way every server passes.
                            markTitle();
                            send('screen.config', { selfMark });
                        }
                        if (localStorage.getItem(monitorKey) === null && !selfAway(data.monitor)) {
                            // Nothing chosen: the monitor shown instead of the viewer's own, or the primary one (an older machine or server may have opened the first a graphics card lists).
                            const wanted = (selfTarget !== null && monitorList.find(item => item.index === selfTarget)) || monitorList.find(item => item.primary);
                            if (wanted && wanted.index !== data.monitor) {
                                monitorSelect.value = String(wanted.index);
                                send('screen.config', { monitor: wanted.index });
                            }
                        }
                        if (soundWanted && soundUnlocked) {
                            startSound();
                        }
                        break;
                    case 'screen.monitor':
                        if (remote.width && (remote.width !== data.width || remote.height !== data.height)) {
                            // The machine's resolution changed: the picture area changes now because of it, not because of the person.
                            monitorChangedAt = performance.now();
                        }
                        remote.width = data.width;
                        remote.height = data.height;
                        resizable = data.resizable !== false;
                        viewChanged();
                        // The monitor's entry shows its size as it is now - the whole list where the machine sends it.
                        // (While one window is the picture, width and height are that window's.)
                        if (data.monitors) {
                            fillMonitors(data.monitors, data.monitor);
                        }
                        else {
                            [...monitorSelect.options].filter(option => Number(option.value) === data.monitor)
                                .forEach(option => option.textContent = `${data.monitor + 1}: ${data.monitorWidth || data.width}×${data.monitorHeight || data.height}`);
                        }
                        if (data.modes) {
                            fillResolutions(data.modes, resolution);
                            resolutionSelect.classList.toggle('hidden', data.modes.length < 2);
                        }
                        if (data.resolutionHeld === 'loop' && window.__screen.resolutionHeld !== 'loop') {
                            setStatus(say('resolutionLoop', 'Die Auflösung des PCs bleibt jetzt, wie sie ist – sie hätte sich sonst immer weiter verkleinert.', 'The PC\'s resolution stays as it is now – it would have kept getting smaller.'), true);
                        }
                        window.__screen.resolutionHeld = data.resolutionHeld || '';
                        if (data.sessionKind) {
                            // Which Windows session the picture is of (a service shows a remote desktop session while nobody is at the console).
                            window.__screen.windowsSession = { id: data.sessionId, kind: data.sessionKind };
                            statusLine.title = data.sessionKind === 'rdp' ? say('sessionRdp', 'Remotedesktop-Sitzung {id}', 'Remote desktop session {id}').replace('{id}', data.sessionId) : '';
                        }
                        if (data.selfView) {
                            onSelf({ selfView: true, monitor: data.monitor });
                        }
                        else {
                            selfAway(data.monitor);
                        }
                        if (data.videoWidth && data.videoHeight) {
                            videoSize = { width: data.videoWidth, height: data.videoHeight };
                        }
                        notifyShell();
                        monitorSelect.value = String(data.monitor);
                        break;
                    case 'screen.monitors':
                        fillMonitors(data.monitors, typeof data.monitor === 'number' ? data.monitor : Number(monitorSelect.value));
                        selfAway(typeof data.monitor === 'number' ? data.monitor : Number(monitorSelect.value));
                        notifyShell();
                        break;
                    case 'screen.self':
                        onSelf(data);
                        break;
                    case 'screen.windows':
                        onWindows(data);
                        break;
                    case 'screen.video':
                        onVideo(data, payload);
                        break;
                    case 'screen.cursor':
                        onCursor(data, payload);
                        break;
                    case 'screen.pointer':
                        if (data.server) {
                            // The remote desktop moved its pointer by itself (not following this mouse): drawn there until this mouse moves again - unless it is just where this page put it.
                            if (lastMove && Math.abs(lastMove.x - data.x) <= 2 && Math.abs(lastMove.y - data.y) <= 2) {
                                break;
                            }
                            // Whether it shows is the session's (screen.pointer local): a pointer it hid stays hidden where it moves it (a game, a 3D view).
                            pointerAt = { x: data.x, y: data.y, visible: data.visible === false ? false : pointerAt.visible };
                            serverPointer = true;
                            window.__screen.serverPointer = { x: data.x, y: data.y };
                            updateCursor();
                            break;
                        }
                        if (data.local) {
                            // Only whether the pointer shows; where it is, this page knows itself.
                            pointerAt = { ...pointerAt, visible: !!data.visible };
                            updateCursor();
                            break;
                        }
                        pointerAt = { x: data.x, y: data.y, visible: !!data.visible };
                        if (!gesture || gesture.kind !== 'pad') {
                            cursor = { x: data.x, y: data.y, w: remote.width, h: remote.height };
                        }
                        updateCursor();
                        break;
                    case 'screen.audio':
                        onAudio(data, payload);
                        break;
                    case 'screen.clip':
                        onRemoteClipboard(data, payload);
                        break;
                    case 'screen.stats':
                        window.__screen.stats = data;
                        countShown();
                        rememberStats(data);
                        window.setTimeout(notifyStats, 0);
                        paintPerf(data);
                        // Fewer colours show as bands in gradients - said here, they are not taken for a fault.
                        statsLine.textContent = [
                            data.fps != null ? Math.round(data.fps) + ' ' + text.fps : '',
                            data.rtt != null ? Math.round(data.rtt) + ' ms' : '',
                            data.colours > 0 && data.colours < 24 ? text.fewerColours : '',
                        ].filter(Boolean).join(' · ');
                        statsLine.title = text.statsTitle
                            .replace('{fps}', data.fps ?? '-').replace('{limit}', data.fpsLimit ?? '-').replace('{rtt}', data.rtt ?? '-')
                            .replace('{kbps}', data.kbps ?? '-').replace('{agent}', data.agentMs ?? '-').replace('{encoder}', data.encoder || '-');
                        break;
                    case 'screen.clip.done':
                        setStatus(text.connected);
                        break;
                    case 'screen.mic':
                        onMicAnswer(data);
                        break;
                    case 'screen.pad.rumble':
                        onRumble(data);
                        break;
                    case 'screen.status':
                        if (data.state === 'unavailable') {
                            showNotice(text.unavailable);
                        }
                        else if (data.state === 'ok') {
                            hideNotice();
                        }
                        else if (data.state === 'nosound') {
                            stopSound(false);
                            setStatus(text.noSound, true);
                        }
                        else if (data.state === 'switching') {
                            shown = false;
                            showNotice(text.switching);
                        }
                        else if (data.state === 'nocad') {
                            setStatus(text.noCad, true);
                        }
                        else if (data.state === 'nopads') {
                            padAvailability = 'nodriver';
                            setStatus(text.padNoDriver, true);
                            notifyShell();
                        }
                        else if (data.state === 'clipfailed') {
                            setStatus(text.clipFailed, true);
                        }
                        else if (data.state === 'error') {
                            setStatus(knownError(data.message) || data.message || text.error, true);
                        }
                        break;
                    case 'screen.ended':
                        ended = true;
                        // Taken by another window, the session lives on (and can be taken back); otherwise it is over.
                        sessionOver = data.reason !== 'taken';
                        statsLine.textContent = '';
                        releaseAll();
                        permanentBusy = false;
                        setInputPaused(false);
                        showPermanent();
                        stopSound(false);
                        stopMic(false);
                        if (data.reason === 'taken') {
                            setStatus(text.taken, true);
                            showNotice(text.taken, text.takeBack, connect);
                        }
                        else {
                            // A reason from the remote desktop itself ("another connection took over this
                            // session") says more than "ended".
                            const why = typeof data.message === 'string' && data.message ? data.message : text.ended;
                            setStatus(why, true);
                            showNotice(why, text.reconnect, connect);
                        }
                        socket && socket.close();
                        break;
                    case 'screen.error': {
                        ended = true;
                        sessionOver = true;
                        permanentBusy = false;
                        setInputPaused(false);
                        showPermanent();
                        const why = knownError(data.message) || data.message || text.error;
                        setStatus(why, true);
                        showNotice(why, text.reconnect, connect);
                        break;
                    }
                    case 'screen.debug':
                        window.__screen.debug.push(data.text);
                        break;
                }
            };

            // ---- mouse ----------------------------------------------------------------------------------
            // Browser coordinates to the machine's: the canvas shows the whole monitor, scaled and maybe zoomed.
            const toRemote = (clientX, clientY) => {
                const box = canvas.getBoundingClientRect();
                return {
                    x: Math.round((clientX - box.left) / box.width * remote.width),
                    y: Math.round((clientY - box.top) / box.height * remote.height),
                    w: remote.width,
                    h: remote.height,
                };
            };
            let moveQueued = null;
            let moveSentAt = 0;
            let lastMove = null;
            // A move says for which picture size it was computed (ScreenFrames: w/h) - the size kept with the point when it was computed, not the one when it goes out a frame
            // later (a screen.monitor may come between): the machine scales it to its monitor as it is when the move arrives.
            const moveData = point => {
                lastMove = { x: point.x, y: point.y };
                return { t: 'm', x: point.x, y: point.y, w: point.w || remote.width, h: point.h || remote.height };
            };
            const sendMove = () => {
                if (moveQueued) {
                    send('screen.input', moveData(moveQueued));
                    if (touchMode) {
                        pointerAt = { ...pointerAt, x: moveQueued.x, y: moveQueued.y, visible: true };
                        placePointer();
                    }
                    moveQueued = null;
                    moveSentAt = performance.now();
                }
            };
            // One move a frame is enough for the eye. The fastest response sends it at once instead - a few
            // milliseconds apart at the least: a mouse that reports a thousand times a second would only
            // fill the line.
            const queueMove = (clientX, clientY) => {
                const first = !moveQueued;
                moveQueued = toRemote(clientX, clientY);
                if (fastResponse() && performance.now() - moveSentAt >= 4) {
                    sendMove();
                }
                else if (first) {
                    requestAnimationFrame(sendMove);
                }
            };
            const flushMove = () => {
                if (moveQueued) {
                    send('screen.input', moveData(moveQueued));
                    moveQueued = null;
                }
            };
            const buttonsDown = new Set();
            const button = (number, down) => {
                if (down ? buttonsDown.has(number) : !buttonsDown.has(number)) {
                    return;
                }
                down ? buttonsDown.add(number) : buttonsDown.delete(number);
                flushMove();
                if (down) {
                    // The caret on the machine is somewhere else now.
                    textBoundary();
                }
                send('screen.input', { t: 'b', b: number, d: down });
            };
            const focusKeyboard = () => {
                if (!coarse && document.activeElement !== sink) {
                    sink.focus({ preventScroll: true });
                }
            };

            canvas.addEventListener('pointerdown', event => {
                unlockSound();
                if (event.pointerType === 'touch') {
                    return;
                }
                touchMode = false;
                placePointer();
                event.preventDefault();
                focusKeyboard();
                canvas.setPointerCapture(event.pointerId);
                queueMove(event.clientX, event.clientY);
                button(event.button, true);
            });
            canvas.addEventListener('pointermove', event => {
                if (event.pointerType !== 'touch') {
                    if (serverPointer) {
                        // This mouse moves again: its own pointer, not the one the remote desktop put somewhere.
                        serverPointer = false;
                        updateCursor();
                    }
                    queueMove(event.clientX, event.clientY);
                }
            });
            canvas.addEventListener('pointerup', event => {
                if (event.pointerType !== 'touch') {
                    queueMove(event.clientX, event.clientY);
                    button(event.button, false);
                }
            });
            canvas.addEventListener('contextmenu', event => event.preventDefault());
            let wheelX = 0;
            let wheelY = 0;
            stage.addEventListener('wheel', event => {
                event.preventDefault();
                const factor = event.deltaMode === 1 ? 40 : event.deltaMode === 2 ? 400 : 1.2;
                wheelY += -event.deltaY * factor;
                wheelX += event.deltaX * factor;
                const dy = Math.trunc(wheelY);
                const dx = Math.trunc(wheelX);
                if (dy || dx) {
                    wheelY -= dy;
                    wheelX -= dx;
                    queueMove(event.clientX, event.clientY);
                    flushMove();
                    send('screen.input', { t: 'w', dy, dx });
                }
            }, { passive: false });

            // ---- touch: one finger is the mouse, two fingers zoom, move the picture or scroll ------------
            const touches = new Map();
            let gesture = null;
            let longPress = 0;
            let lastTap = { time: 0, x: 0, y: 0 };
            // Tap, then touch again within this time and this near: the left button goes down and stays down while the
            // finger does - to select text or move something, as on a laptop's trackpad. Also after a double tap (tap,
            // tap, hold). Holding still then is not a right click - and right after a tap a finger never makes one:
            // the ring does not even show. On the touchpad it does not matter where the finger touches again (as on a
            // laptop's); touching the picture directly, a touch somewhere else is a new tap.
            // Short, as on a laptop's trackpad: with longer, tapping and then moving the cursor straight away (the
            // most common thing on the pad) held the left button and dragged instead.
            const dragWindowMs = 300;
            const recentTap = () => performance.now() - lastTap.time < dragWindowMs;
            const tapAgain = event => recentTap() && (pointerMode === 'touchpad' || Math.hypot(event.clientX - lastTap.x, event.clientY - lastTap.y) < 80);
            // How a finger makes a right click (Settings - Sessions): holding it still, tapping with two fingers, or
            // either; and how long holding takes.
            const rightClickMode = ['both', 'two', 'long'].includes(document.body.dataset.rightClick) ? document.body.dataset.rightClick : 'both';
            const holdMs = Math.min(1500, Math.max(300, parseInt(document.body.dataset.holdMs, 10) || 550));
            const holdRightClicks = rightClickMode !== 'two';
            const twoFingerRightClicks = rightClickMode !== 'long';
            // How long a finger may rest and still have tapped: until holding would right-click (without that, a
            // little longer than a quick tap).
            const tapMs = holdRightClicks ? holdMs : 500;
            const wasTap = () => !gesture.moved && performance.now() - gesture.start < tapMs;
            // Touching again presses the left button a moment later (or as soon as the finger moves or lifts): a second
            // finger in that moment makes it a two-finger gesture without a stray left click.
            let pendingPress = null;
            let pressTimer = 0;
            const pressNow = () => {
                window.clearTimeout(pressTimer);
                if (pendingPress) {
                    const press = pendingPress;
                    pendingPress = null;
                    press();
                }
            };
            const pressSoon = press => {
                pendingPress = press;
                window.clearTimeout(pressTimer);
                pressTimer = window.setTimeout(pressNow, 100);
            };
            const dropPress = () => {
                window.clearTimeout(pressTimer);
                const pending = !!pendingPress;
                pendingPress = null;
                return pending;
            };
            // The ring that fills while a finger is held: it appears after a moment (a tap shows nothing) and is
            // full exactly when the right click happens.
            const holdRing = document.createElement('div');
            holdRing.className = 'hold-ring';
            holdRing.setAttribute('aria-hidden', 'true');
            holdRing.innerHTML = '<svg viewBox="0 0 64 64"><circle class="track" cx="32" cy="32" r="28"></circle><circle class="fill" cx="32" cy="32" r="28"></circle></svg>';
            document.body.appendChild(holdRing);
            // Only once half of the time to hold is gone: a slow tap or a finger resting before a swipe is no
            // right click and shows none coming.
            const ringDelay = Math.max(200, Math.round(holdMs / 2));
            let ringTimer = 0;
            const showRingAt = (x, y) => {
                window.clearTimeout(ringTimer);
                holdRing.classList.remove('show', 'done');
                holdRing.style.left = x + 'px';
                holdRing.style.top = y + 'px';
                holdRing.style.setProperty('--hold', Math.max(50, holdMs - ringDelay) + 'ms');
                ringTimer = window.setTimeout(() => {
                    // Restart the animation from empty.
                    void holdRing.offsetWidth;
                    holdRing.classList.add('show');
                }, ringDelay);
            };
            const hideRing = () => {
                window.clearTimeout(ringTimer);
                holdRing.classList.remove('show');
            };
            const ringDone = () => {
                window.clearTimeout(ringTimer);
                holdRing.classList.add('show', 'done');
                try {
                    if (navigator.vibrate) {
                        navigator.vibrate(15);
                    }
                }
                catch {
                    // No vibration on this device.
                }
                window.setTimeout(() => holdRing.classList.remove('show', 'done'), 300);
            };
            // Where the touchpad's cursor is on the screen: there the ring stands, because there it clicks.
            const cursorOnScreen = () => {
                const at = ensureCursor();
                const box = canvas.getBoundingClientRect();
                return remote.width
                    ? { x: box.left + at.x * box.width / remote.width, y: box.top + at.y * box.height / remote.height }
                    : { x: box.left + box.width / 2, y: box.top + box.height / 2 };
            };
            const ensureCursor = () => {
                if (!cursor) {
                    cursor = pointerAt.x || pointerAt.y
                        ? { x: pointerAt.x, y: pointerAt.y, w: remote.width, h: remote.height }
                        : { x: Math.round(remote.width / 2), y: Math.round(remote.height / 2), w: remote.width, h: remote.height };
                }
                return cursor;
            };
            // Whether the picture is larger than what is seen of it: zoomed in, or the keyboard is up.
            const viewOverflows = () => {
                const box = canvas.getBoundingClientRect();
                const area = stage.getBoundingClientRect();
                return box.width > area.width + 1 || box.height > area.height + 1;
            };
            // Then the picture follows the cursor, so it never leaves what is seen.
            const keepCursorInView = () => {
                const at = cursor || (pointerAt.x || pointerAt.y ? pointerAt : null);
                if (!at || !remote.width || !viewOverflows()) {
                    return;
                }
                const box = canvas.getBoundingClientRect();
                const area = stage.getBoundingClientRect();
                const x = box.left + at.x * box.width / remote.width;
                const y = box.top + at.y * box.height / remote.height;
                const margin = 40;
                const shiftX = x < area.left + margin ? area.left + margin - x : x > area.right - margin ? area.right - margin - x : 0;
                const shiftY = y < area.top + margin ? area.top + margin - y : y > area.bottom - margin ? area.bottom - margin - y : 0;
                if (shiftX || shiftY) {
                    panX += shiftX;
                    panY += shiftY;
                    layout();
                }
            };
            const showCursor = () => {
                pointerAt = { ...pointerAt, x: cursor.x, y: cursor.y, visible: true };
                placePointer();
                keepCursorInView();
            };
            let cursorQueued = false;
            // A finger on the touchpad: the cursor moves by as much, a little faster the quicker the finger is.
            const moveCursorBy = (dx, dy) => {
                const at = ensureCursor();
                const box = canvas.getBoundingClientRect();
                const factor = box.width ? remote.width / box.width : 1;
                const speed = 1 + Math.min(2, Math.hypot(dx, dy) / 15);
                at.x = Math.max(0, Math.min(remote.width - 1, Math.round(at.x + dx * factor * speed)));
                at.y = Math.max(0, Math.min(remote.height - 1, Math.round(at.y + dy * factor * speed)));
                at.w = remote.width;
                at.h = remote.height;
                if (!cursorQueued) {
                    cursorQueued = true;
                    requestAnimationFrame(() => {
                        cursorQueued = false;
                        send('screen.input', moveData(cursor));
                        showCursor();
                    });
                }
            };
            const buttonAtCursor = (number, down) => {
                const at = ensureCursor();
                send('screen.input', moveData(at));
                button(number, down);
            };
            const clickAtCursor = number => {
                buttonAtCursor(number, true);
                button(number, false);
                showCursor();
            };
            const tap = (clientX, clientY, number) => {
                queueMove(clientX, clientY);
                flushMove();
                button(number, true);
                button(number, false);
            };
            stage.addEventListener('pointerdown', event => {
                if (event.pointerType !== 'touch') {
                    return;
                }
                unlockSound();
                touchMode = true;
                event.preventDefault();
                touches.set(event.pointerId, { x: event.clientX, y: event.clientY, startX: event.clientX, startY: event.clientY });
                try {
                    stage.setPointerCapture(event.pointerId);
                }
                catch {
                    // A pointer the browser no longer knows: the gesture works without the capture.
                }
                window.clearTimeout(longPress);
                if (touches.size === 1 && pointerMode === 'touchpad') {
                    const now = performance.now();
                    gesture = { kind: 'pad', moved: false, dragging: false, start: now, x: event.clientX, y: event.clientY };
                    // Tap, then touch again: dragging with the left button, as on a laptop's trackpad.
                    if (tapAgain(event)) {
                        gesture.dragging = true;
                        pressSoon(() => buttonAtCursor(0, true));
                    }
                    if (holdRightClicks && !gesture.dragging) {
                        const at = cursorOnScreen();
                        showRingAt(at.x, at.y);
                        longPress = window.setTimeout(() => {
                            if (gesture && gesture.kind === 'pad' && !gesture.moved && !gesture.dragging) {
                                gesture.kind = 'done';
                                ringDone();
                                clickAtCursor(2);
                            }
                        }, holdMs);
                    }
                }
                else if (touches.size === 1) {
                    gesture = { kind: 'one', moved: false, dragging: false, start: performance.now() };
                    if (tapAgain(event)) {
                        // Tap, then touch again: the left button down right here, held as long as the finger is.
                        gesture.dragging = true;
                        const x = event.clientX;
                        const y = event.clientY;
                        pressSoon(() => {
                            queueMove(x, y);
                            flushMove();
                            button(0, true);
                        });
                    }
                    else if (holdRightClicks && !recentTap()) {
                        showRingAt(event.clientX, event.clientY);
                        longPress = window.setTimeout(() => {
                            if (gesture && gesture.kind === 'one' && !gesture.moved) {
                                gesture.kind = 'done';
                                ringDone();
                                tap(event.clientX, event.clientY, 2);
                            }
                        }, holdMs);
                    }
                }
                else if (touches.size === 2) {
                    hideRing();
                    if (gesture && gesture.dragging && !dropPress()) {
                        button(0, false);
                    }
                    window.clearTimeout(longPress);
                    const [a, b] = [...touches.values()];
                    gesture = {
                        kind: 'two', moved: false, start: performance.now(),
                        distance: Math.hypot(a.x - b.x, a.y - b.y), zoom,
                        centerX: (a.x + b.x) / 2, centerY: (a.y + b.y) / 2, panX, panY,
                    };
                }
                else if (touches.size === 3) {
                    // Three fingers, tapped: the controls - in full screen the bar is away, and a picture that
                    // fills the screen leaves no other place to ask for it.
                    window.clearTimeout(longPress);
                    hideRing();
                    gesture = { kind: 'three', moved: false, start: gesture ? gesture.start : performance.now() };
                }
            });
            stage.addEventListener('pointermove', event => {
                const touch = touches.get(event.pointerId);
                if (!touch) {
                    return;
                }
                event.preventDefault();
                touch.x = event.clientX;
                touch.y = event.clientY;
                if (!gesture) {
                    return;
                }
                if (gesture.kind === 'three') {
                    if (Math.hypot(touch.x - touch.startX, touch.y - touch.startY) > 14) {
                        gesture.moved = true;
                    }
                    return;
                }
                if (gesture.kind === 'pad') {
                    const dx = touch.x - gesture.x;
                    const dy = touch.y - gesture.y;
                    gesture.x = touch.x;
                    gesture.y = touch.y;
                    if (!gesture.moved && Math.hypot(touch.x - touch.startX, touch.y - touch.startY) > 6) {
                        gesture.moved = true;
                        window.clearTimeout(longPress);
                        hideRing();
                    }
                    if (gesture.moved) {
                        pressNow();
                        moveCursorBy(dx, dy);
                    }
                    return;
                }
                if (gesture.kind === 'one') {
                    if (!gesture.moved && Math.hypot(touch.x - touch.startX, touch.y - touch.startY) > 8) {
                        gesture.moved = true;
                        window.clearTimeout(longPress);
                        hideRing();
                        // Finger down and moving: a drag with the left button, like a mouse (already down after a
                        // tap and touching again).
                        if (!gesture.dragging) {
                            queueMove(touch.startX, touch.startY);
                            flushMove();
                            button(0, true);
                            gesture.dragging = true;
                        }
                    }
                    if (gesture.dragging) {
                        pressNow();
                        queueMove(touch.x, touch.y);
                    }
                }
                else if (gesture.kind === 'two' && touches.size === 2) {
                    const [a, b] = [...touches.values()];
                    const distance = Math.hypot(a.x - b.x, a.y - b.y);
                    const centerX = (a.x + b.x) / 2;
                    const centerY = (a.y + b.y) / 2;
                    if (!gesture.moved && (Math.abs(distance - gesture.distance) > 12 || Math.hypot(centerX - gesture.centerX, centerY - gesture.centerY) > 8)) {
                        gesture.moved = true;
                    }
                    const pinching = Math.abs(distance - gesture.distance) > 30 || gesture.zoom > 1 || gesture.pinched;
                    if (pinching) {
                        gesture.pinched = true;
                        const box = stage.getBoundingClientRect();
                        const next = Math.min(5, Math.max(1, gesture.zoom * distance / gesture.distance));
                        // Keep the point between the fingers under the fingers.
                        const originX = (gesture.centerX - box.left - gesture.panX) / gesture.zoom;
                        const originY = (gesture.centerY - box.top - gesture.panY) / gesture.zoom;
                        zoom = next;
                        panX = centerX - box.left - originX * next;
                        panY = centerY - box.top - originY * next;
                        layout();
                    }
                    else if (gesture.moved) {
                        const moved = centerY - (gesture.lastY ?? gesture.centerY);
                        const step = moved * 4;
                        gesture.lastY = centerY;
                        // The picture is taller than what is seen of it (the keyboard is up): two fingers move
                        // the view first, and scroll on the machine once the view is at its end.
                        if (viewOverflows() && Math.abs(moved) >= 1) {
                            const before = panY;
                            panY += moved;
                            layout();
                            if (Math.abs(panY - before) >= 1) {
                                return;
                            }
                        }
                        if (Math.abs(step) >= 1) {
                            // On the touchpad the cursor stays where it is and scrolls there.
                            if (pointerMode !== 'touchpad') {
                                queueMove(centerX, centerY);
                                flushMove();
                            }
                            send('screen.input', { t: 'w', dy: Math.round(step), dx: 0 });
                        }
                    }
                }
            });
            // The controls of the session: the shell's toolbar when the page is inside it, its own bar otherwise.
            const toggleControls = () => {
                window.__screen.controls = (window.__screen.controls || 0) + 1;
                try {
                    if (embedded && typeof window.parent.MatgateToggleControls === 'function') {
                        window.parent.MatgateToggleControls();
                        return;
                    }
                }
                catch {
                }
                const own = document.querySelector('.bar');
                if (document.body.classList.contains('fs') && own) {
                    own.classList.toggle('show');
                }
            };
            const endTouch = event => {
                if (!touches.has(event.pointerId)) {
                    return;
                }
                touches.delete(event.pointerId);
                window.clearTimeout(longPress);
                if (!holdRing.classList.contains('done')) {
                    hideRing();
                }
                if (!gesture) {
                    return;
                }
                if (gesture.kind === 'pad') {
                    if (gesture.dragging) {
                        pressNow();
                        button(0, false);
                        // Down and up again without moving: the second tap of a double tap - a third touch then drags.
                        lastTap = wasTap() ? { time: performance.now(), x: event.clientX, y: event.clientY } : { time: 0, x: 0, y: 0 };
                    }
                    else if (wasTap()) {
                        clickAtCursor(0);
                        lastTap = { time: performance.now(), x: event.clientX, y: event.clientY };
                    }
                    gesture = null;
                    return;
                }
                if (gesture.kind === 'done') {
                    gesture = null;
                    return;
                }
                if (gesture.kind === 'three') {
                    if (touches.size === 0) {
                        if (!gesture.moved && performance.now() - gesture.start < 600) {
                            toggleControls();
                        }
                        gesture = null;
                    }
                    return;
                }
                if (gesture.kind === 'one') {
                    if (gesture.dragging) {
                        pressNow();
                        queueMove(event.clientX, event.clientY);
                        button(0, false);
                        lastTap = wasTap() ? { time: performance.now(), x: event.clientX, y: event.clientY } : { time: 0, x: 0, y: 0 };
                    }
                    else if (!gesture.moved) {
                        tap(event.clientX, event.clientY, 0);
                        lastTap = { time: performance.now(), x: event.clientX, y: event.clientY };
                    }
                    gesture = null;
                }
                else if (gesture.kind === 'two' && touches.size === 0) {
                    // Two fingers, tapped: the right mouse button (unless only holding is to do that).
                    if (twoFingerRightClicks && !gesture.moved && performance.now() - gesture.start < 400) {
                        if (pointerMode === 'touchpad') {
                            clickAtCursor(2);
                        }
                        else {
                            tap(gesture.centerX, gesture.centerY, 2);
                        }
                    }
                    gesture = null;
                }
            };
            stage.addEventListener('pointerup', endTouch);
            stage.addEventListener('pointercancel', endTouch);

            // ---- keyboard: scan codes, so the machine's own layout applies ------------------------------
            const SCAN = {
                Escape: 0x01, Digit1: 0x02, Digit2: 0x03, Digit3: 0x04, Digit4: 0x05, Digit5: 0x06, Digit6: 0x07, Digit7: 0x08, Digit8: 0x09, Digit9: 0x0a, Digit0: 0x0b,
                Minus: 0x0c, Equal: 0x0d, Backspace: 0x0e, Tab: 0x0f, KeyQ: 0x10, KeyW: 0x11, KeyE: 0x12, KeyR: 0x13, KeyT: 0x14, KeyY: 0x15, KeyU: 0x16, KeyI: 0x17,
                KeyO: 0x18, KeyP: 0x19, BracketLeft: 0x1a, BracketRight: 0x1b, Enter: 0x1c, ControlLeft: 0x1d, KeyA: 0x1e, KeyS: 0x1f, KeyD: 0x20, KeyF: 0x21,
                KeyG: 0x22, KeyH: 0x23, KeyJ: 0x24, KeyK: 0x25, KeyL: 0x26, Semicolon: 0x27, Quote: 0x28, Backquote: 0x29, ShiftLeft: 0x2a, Backslash: 0x2b,
                KeyZ: 0x2c, KeyX: 0x2d, KeyC: 0x2e, KeyV: 0x2f, KeyB: 0x30, KeyN: 0x31, KeyM: 0x32, Comma: 0x33, Period: 0x34, Slash: 0x35, ShiftRight: 0x36,
                NumpadMultiply: 0x37, AltLeft: 0x38, Space: 0x39, CapsLock: 0x3a, F1: 0x3b, F2: 0x3c, F3: 0x3d, F4: 0x3e, F5: 0x3f, F6: 0x40, F7: 0x41,
                F8: 0x42, F9: 0x43, F10: 0x44, ScrollLock: 0x46, Numpad7: 0x47, Numpad8: 0x48, Numpad9: 0x49, NumpadSubtract: 0x4a, Numpad4: 0x4b,
                Numpad5: 0x4c, Numpad6: 0x4d, NumpadAdd: 0x4e, Numpad1: 0x4f, Numpad2: 0x50, Numpad3: 0x51, Numpad0: 0x52, NumpadDecimal: 0x53,
                IntlBackslash: 0x56, F11: 0x57, F12: 0x58, IntlRo: 0x73, F13: 0x64, F14: 0x65, F15: 0x66, F16: 0x67, F17: 0x68, F18: 0x69, F19: 0x6a,
            };
            const EXTENDED = {
                NumpadEnter: 0x1c, ControlRight: 0x1d, NumpadDivide: 0x35, PrintScreen: 0x37, AltRight: 0x38, NumLock: 0x45, Home: 0x47, ArrowUp: 0x48,
                PageUp: 0x49, ArrowLeft: 0x4b, ArrowRight: 0x4d, End: 0x4f, ArrowDown: 0x50, PageDown: 0x51, Insert: 0x52, Delete: 0x53,
                MetaLeft: 0x5b, MetaRight: 0x5c, ContextMenu: 0x5d, OSLeft: 0x5b, OSRight: 0x5c,
            };
            // A phone's keyboard often names no key position, only the key.
            const BY_KEY = { Backspace: 'Backspace', Enter: 'Enter', Tab: 'Tab', Escape: 'Escape', ArrowLeft: 'ArrowLeft', ArrowRight: 'ArrowRight', ArrowUp: 'ArrowUp', ArrowDown: 'ArrowDown', Delete: 'Delete', Home: 'Home', End: 'End' };
            const scanOf = event => {
                let code = event.code || BY_KEY[event.key] || '';
                // On a Mac, Cmd does what Ctrl does on Windows.
                if (isMac && (code === 'MetaLeft' || code === 'MetaRight')) {
                    code = 'ControlLeft';
                }
                const ks = keysymOf(event, code);
                // AltGr pressed with a character: Windows browsers report it as Ctrl+Alt, which must not reach
                // a VNC server as modifiers of that character.
                const ag = !!(event.getModifierState && event.getModifierState('AltGraph')) && String(event.key).length === 1;
                if (code in SCAN) {
                    return { s: SCAN[code], e: false, code, ks, ag };
                }
                if (code in EXTENDED) {
                    return { s: EXTENDED[code], e: true, code, ks, ag };
                }
                return null;
            };
            const KEYSYM = {
                Backspace: 0xff08, Tab: 0xff09, Enter: 0xff0d, NumpadEnter: 0xff8d, Escape: 0xff1b, Delete: 0xffff, Home: 0xff50, ArrowLeft: 0xff51,
                ArrowUp: 0xff52, ArrowRight: 0xff53, ArrowDown: 0xff54, PageUp: 0xff55, PageDown: 0xff56, End: 0xff57, Insert: 0xff63,
                ShiftLeft: 0xffe1, ShiftRight: 0xffe2, ControlLeft: 0xffe3, ControlRight: 0xffe4, AltLeft: 0xffe9, AltRight: 0xffea,
                MetaLeft: 0xffeb, MetaRight: 0xffec, OSLeft: 0xffeb, OSRight: 0xffec, CapsLock: 0xffe5, NumLock: 0xff7f, ScrollLock: 0xff14,
                Pause: 0xff13, ContextMenu: 0xff67, PrintScreen: 0xff61, Space: 0x20,
                F1: 0xffbe, F2: 0xffbf, F3: 0xffc0, F4: 0xffc1, F5: 0xffc2, F6: 0xffc3, F7: 0xffc4, F8: 0xffc5, F9: 0xffc6, F10: 0xffc7, F11: 0xffc8, F12: 0xffc9,
            };
            const keysymOf = (event, code) => {
                const name = String(event.key || '');
                if (name === 'AltGraph') {
                    return 0xfe03;
                }
                if ([...name].length === 1) {
                    const point = name.codePointAt(0);
                    return point < 0x100 ? point : 0x01000000 + point;
                }
                return KEYSYM[code] || KEYSYM[name] || 0;
            };
            // Keys that come without a keyboard event (the key bar, Ctrl+V after a paste).
            const KEYSYM_BY_SCAN = { '1': 0xff1b, '15': 0xff09, '14': 0xff08, '28': 0xff0d, '29': 0xffe3, '56': 0xffe9, '83e': 0xffff, '75e': 0xff51, '72e': 0xff52, '80e': 0xff54, '77e': 0xff53, '91e': 0xffeb, '47': 0x76 };
            const keysDown = new Map();
            const key = (scan, down) => {
                const id = scan.s + (scan.e ? 'e' : '');
                let ks = scan.ks || KEYSYM_BY_SCAN[id] || 0;
                if (down) {
                    keysDown.set(id, { ...scan, ks });
                }
                else {
                    // Released as what it was pressed as (Shift may have gone up first: "A" down, "a" up).
                    const held = keysDown.get(id);
                    if (!held) {
                        return;
                    }
                    ks = held.ks || ks;
                    keysDown.delete(id);
                }
                send('screen.input', { t: 'k', s: scan.s, e: scan.e, d: down, ks, ag: down && !!scan.ag });
            };
            const releaseAll = () => {
                if (keysDown.size || buttonsDown.size) {
                    send('screen.input', { t: 'r' });
                }
                keysDown.clear();
                buttonsDown.clear();
                // The machine has let go of everything; the bar only has to show it.
                dropSticky(false);
                heldPaste && window.clearTimeout(heldPaste.timer);
                heldPaste = null;
            };

            // Ctrl+V / Shift+Insert: the key press waits a moment for the browser's paste event, the only way
            // to see what is on this device's clipboard. With something there, it goes to the machine's
            // clipboard and is pasted there; otherwise the key press goes on as it is.
            let heldPaste = null;
            const swallowed = new Set();
            const isPasteChord = event => !event.altKey
                && ((((isMac ? event.metaKey : event.ctrlKey) && !event.shiftKey) && (event.code === 'KeyV' || String(event.key).toLowerCase() === 'v'))
                    || (event.shiftKey && !event.ctrlKey && event.code === 'Insert'));
            const passPasteOn = () => {
                if (!heldPaste) {
                    return;
                }
                window.clearTimeout(heldPaste.timer);
                const scan = heldPaste.scan;
                heldPaste = null;
                key(scan, true);
                key(scan, false);
            };

            window.addEventListener('keydown', event => {
                unlockSound();
                writePendingClipboard();
                // The bar's own controls keep their keys (choosing a monitor with the arrow keys).
                if (event.target instanceof HTMLSelectElement || (event.target instanceof Element && event.target.closest('#auth, #windows'))) {
                    return;
                }
                if (event.isComposing || event.key === 'Process' || event.keyCode === 229 || typesText(event)) {
                    return;
                }
                const scan = scanOf(event);
                if (!scan) {
                    return;
                }
                if (event.ctrlKey && event.altKey && event.shiftKey && (event.key === 'ArrowRight' || event.key === 'ArrowLeft') && monitorList.length > 1) {
                    // Ctrl+Alt+Shift+arrow: the next (or the previous) monitor - this page's own, not sent to the machine.
                    event.preventDefault();
                    swallowed.add(scan.code);
                    nextMonitor(event.key === 'ArrowRight' ? 1 : -1);
                    return;
                }
                if (isPasteChord(event)) {
                    // Not cancelled: the browser fires "paste" only for a key press that was not.
                    if (document.activeElement !== sink) {
                        sink.focus({ preventScroll: true });
                    }
                    if (!heldPaste) {
                        heldPaste = { scan, timer: window.setTimeout(passPasteOn, 300) };
                    }
                    swallowed.add(scan.code);
                    return;
                }
                event.preventDefault();
                key(scan, true);
                if (!/^(Shift|Control|Alt|Meta|OS|CapsLock)/.test(scan.code)) {
                    // An arrow key, Tab, a shortcut: what is typed next does not continue what was typed before.
                    textBoundary();
                }
            });
            window.addEventListener('keyup', event => {
                const scan = typesText(event) ? null : scanOf(event);
                if (!scan) {
                    return;
                }
                event.preventDefault();
                if (swallowed.delete(scan.code)) {
                    return;
                }
                key(scan, false);
            });

            // Text from a phone's keyboard, an input method or dictation arrives as text, not as keys - and it
            // is revised afterwards: autocorrection replaces a word, dictation rewrites half a sentence, a
            // composition grows letter by letter. So the hidden field keeps what was typed, exactly as the
            // keyboard left it, and every change goes to the machine as the difference to what it already has:
            // backspaces for what went, then the new text. (Emptying the field under the keyboard, or refusing
            // its input, makes dictation and autocorrection send everything again - that was the doubled text.)
            //
            // One character always stays in the field, so that Backspace has something to delete and is
            // reported at all: a phone sends no key for it.
            const MARK = ' ';
            const BACKSPACE = { s: 0x0e, e: false };
            const ENTER = { s: 0x1c, e: false };
            let composing = false;
            let typed = MARK;
            sink.value = MARK;
            const tapKey = scan => {
                key(scan, true);
                key(scan, false);
            };
            // Whether this key press is a phone's keyboard typing: then the field takes it. Shortcuts and keys
            // without text stay keys.
            const typesText = event => coarse && document.activeElement === sink && !event.ctrlKey && !event.altKey && !event.metaKey
                && ([...String(event.key || '')].length === 1 || event.key === 'Backspace' || event.key === 'Enter');
            // What comes next has nothing to do with what was typed before (a click, an arrow key, a finished
            // line). Emptying the field is only safe when the keyboard has nothing in flight - dictation that is
            // still running delivers its whole text again into an emptied field, and a phone blurs and focuses
            // the field in the middle of one. So unless it has been quiet for a moment, the text stays and only
            // counts as done: up to `floor` it belongs to somewhere else on the machine.
            let floor = MARK.length;
            let lastTextAt = 0;
            const quiet = () => !composing && Date.now() - lastTextAt > 2000;
            const clearText = () => {
                if (sink.value !== MARK) {
                    sink.value = MARK;
                }
                typed = MARK;
                floor = MARK.length;
            };
            const textBoundary = () => {
                if (quiet()) {
                    clearText();
                }
                else {
                    floor = typed.length;
                }
            };
            const typeText = added => {
                let run = '';
                const flush = () => {
                    if (run) {
                        send('screen.input', { t: 'u', text: run });
                        run = '';
                    }
                };
                for (const character of added) {
                    if (character === '\n' || character === '\r') {
                        flush();
                        tapKey(ENTER);
                    }
                    else {
                        run += character;
                    }
                }
                flush();
                if (added) {
                    // Ctrl or Alt from the key bar counted for this one key.
                    dropSticky(true);
                }
            };
            // Brings the machine up to date with the field.
            const syncText = () => {
                const now = sink.value;
                const before = typed;
                if (now === before) {
                    return;
                }
                lastTextAt = Date.now();
                typed = now;
                let same = 0;
                const limit = Math.min(before.length, now.length);
                while (same < limit && before.charCodeAt(same) === now.charCodeAt(same)) {
                    same++;
                }
                // Not between the two halves of one character.
                if (same > 0 && (before.charCodeAt(same - 1) & 0xfc00) === 0xd800) {
                    same--;
                }
                if (same < floor) {
                    if (now.length > same) {
                        // The keyboard rewrote text that is no longer where the caret is: nothing to do for it
                        // on the machine. From here on the field counts as it is.
                        floor = now.length;
                        return;
                    }
                    // Backspace past what was typed here - it deletes on the machine all the same.
                    floor = same;
                }
                // The placeholder is no character on the machine; when it alone goes, that is Backspace in a
                // field with nothing typed.
                let gone = [...before.slice(Math.max(same, MARK.length))].length;
                if (same < MARK.length && gone === 0 && now.length === 0) {
                    gone = 1;
                }
                for (let i = 0; i < gone; i++) {
                    tapKey(BACKSPACE);
                }
                const added = now.slice(same);
                typeText(added);
                if (/[\r\n]/.test(added)) {
                    // A finished line: what follows is new text.
                    floor = typed.length;
                }
            };
            const settleText = () => {
                if (!composing && sink.value === '') {
                    clearText();
                }
            };
            sink.addEventListener('compositionstart', () => composing = true);
            sink.addEventListener('compositionend', () => {
                composing = false;
                syncText();
                settleText();
            });
            sink.addEventListener('beforeinput', event => {
                // Pasting has its own way (the machine's clipboard), and the field's own undo means nothing there.
                if (/^(insertFromPaste|insertFromDrop|historyUndo|historyRedo)$/.test(event.inputType)) {
                    event.preventDefault();
                }
            });
            sink.addEventListener('input', () => {
                syncText();
                settleText();
            });
            sink.addEventListener('focus', () => {
                if (quiet()) {
                    clearText();
                }
            });
            sink.addEventListener('blur', () => {
                composing = false;
                syncText();
            });

            // Nothing stays pressed on the machine when this page loses the keyboard.
            window.addEventListener('blur', releaseAll);
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState !== 'visible') {
                    releaseAll();
                }
                else if (!ended && (!socket || socket.readyState > WebSocket.OPEN)) {
                    connect();
                }
            });

            // The key bar: the user's own buttons (Account -> Key bar) - single keys, shortcuts, and modifiers
            // that stay down for the next key.
            const barButtons = JSON.parse(document.body.dataset.keys || '[]');
            const keyBar = $('keys');
            keyBar.classList.toggle('none', !barButtons.length);
            // The sticky buttons that are down: id -> their modifiers.
            const sticky = new Map();
            const scanId = scan => scan.s + (scan.e ? 'e' : '');
            // Lets go of what the sticky buttons hold; `tell` is false when the machine has done so already.
            const dropSticky = tell => {
                if (tell) {
                    sticky.forEach(mods => [...mods].reverse().forEach(mod => key(mod, false)));
                }
                sticky.clear();
                keyBar.querySelectorAll('.on').forEach(item => item.classList.remove('on'));
            };
            const pressBarButton = async (button, item) => {
                if (button.sticky) {
                    if (sticky.has(button.id)) {
                        [...button.mods].reverse().forEach(mod => key(mod, false));
                        sticky.delete(button.id);
                    }
                    else {
                        button.mods.forEach(mod => key(mod, true));
                        sticky.set(button.id, button.mods);
                    }
                    item.classList.toggle('on', sticky.has(button.id));
                    return;
                }
                if (button.action === 'cad') {
                    // Windows takes Ctrl+Alt+Del from nobody but itself.
                    dropSticky(true);
                    send('screen.sas', {});
                    return;
                }
                if (button.action === 'paste' && !remoteHas('', [])) {
                    // What is on this device's clipboard goes along; without access to it the keys go alone -
                    // and so they do for what was copied on the machine itself.
                    let clip = '';
                    try {
                        clip = await navigator.clipboard.readText();
                    }
                    catch {
                    }
                    if (clip && !remoteHas(clip, [])) {
                        remoteClip = null;
                        dropSticky(true);
                        textBoundary();
                        setStatus(text.pasting);
                        send('screen.clip.set', { kind: 'text', paste: true }, encoder.encode(clip));
                        return;
                    }
                }
                // A modifier that a sticky button holds already is not pressed a second time.
                const mods = button.mods.filter(mod => !keysDown.has(scanId(mod)));
                mods.forEach(mod => key(mod, true));
                if (button.key) {
                    tapKey(button.key);
                }
                else if (button.text) {
                    // A character: as text, so that the machine's own keyboard layout decides where it sits.
                    send('screen.input', { t: 'u', text: button.text });
                }
                [...mods].reverse().forEach(mod => key(mod, false));
                // What is typed next does not continue what was typed before.
                textBoundary();
                dropSticky(true);
            };
            // ---- the device's keyboard ---------------------------------------------------------------
            // It lies over the bottom of the page. The page ends above it: the key bar sits on top of the
            // keyboard, and the picture is what is left - at its size, with the view moved to where the cursor
            // is, or (the option) at a resolution that fits the room.
            const applyKeyboardInset = value => {
                const inset = Math.max(0, Math.round(Number(value) || 0));
                if (inset === keyboardInset) {
                    return;
                }
                keyboardInset = inset;
                document.body.style.paddingBottom = inset ? inset + 'px' : '';
                keyBar.classList.toggle('kb', inset > 0);
                layout();
                keepCursorInView();
                notifyShell();
            };
            window.MatgateKeyboardInset = applyKeyboardInset;
            if (!embedded) {
                // On its own the page sees the keyboard itself. Android reports its rectangle (and is told to
                // lay the keyboard over the page instead of resizing it); iOS shrinks the visual viewport.
                try {
                    if ('virtualKeyboard' in navigator) {
                        navigator.virtualKeyboard.overlaysContent = true;
                        navigator.virtualKeyboard.addEventListener('geometrychange', () => measureKeyboard());
                    }
                }
                catch {
                }
                const measureKeyboard = () => {
                    const keyboard = navigator.virtualKeyboard;
                    const view = window.visualViewport;
                    let inset = 0;
                    if (keyboard && keyboard.boundingRect && keyboard.boundingRect.height > 0) {
                        inset = window.innerHeight - keyboard.boundingRect.top;
                    }
                    else if (view && window.innerHeight - (view.offsetTop + view.height) > 120) {
                        inset = window.innerHeight - (view.offsetTop + view.height);
                    }
                    applyKeyboardInset(inset);
                };
                if (window.visualViewport) {
                    window.visualViewport.addEventListener('resize', measureKeyboard);
                    window.visualViewport.addEventListener('scroll', measureKeyboard);
                }
            }

            // A tap on a button of the bar must not take the keyboard away. Preventing pointerdown is not enough on
            // phones: the tap's touchend still moves the focus off the hidden field, and the device keyboard closes.
            // So a short tap is taken on touchend (which then neither moves the focus nor clicks a second time), and
            // the field keeps the focus; a swipe along the bar stays a swipe.
            const tapKeepsKeyboard = (item, action) => {
                let start = null;
                item.addEventListener('touchstart', event => {
                    const touch = event.changedTouches[0];
                    start = touch ? { x: touch.clientX, y: touch.clientY, field: /^(TEXTAREA|INPUT)$/.test((document.activeElement || {}).tagName || '') ? document.activeElement : null } : null;
                }, { passive: true });
                item.addEventListener('touchend', event => {
                    const touch = event.changedTouches[0];
                    const was = start;
                    start = null;
                    if (!was || !touch || Math.abs(touch.clientX - was.x) > 10 || Math.abs(touch.clientY - was.y) > 10) {
                        return;
                    }

                    event.preventDefault();
                    action();
                    if (was.field && document.activeElement !== was.field) {
                        was.field.focus({ preventScroll: true });
                    }
                }, { passive: false });
                item.addEventListener('touchcancel', () => { start = null; });
                item.addEventListener('click', action);
            };
            barButtons.forEach(button => {
                const item = document.createElement('button');
                item.type = 'button';
                item.textContent = button.label;
                item.title = button.title;
                item.dataset.id = button.id;
                // The bar's buttons must not take the keyboard away from the picture.
                item.addEventListener('pointerdown', event => event.preventDefault());
                tapKeepsKeyboard(item, () => pressBarButton(button, item));
                keyBar.appendChild(item);
            });
            // The bar is the user's own (Account -> Key bar): its last button leads there. Only inside the
            // shell, which has a place to open that page in.
            if (barButtons.length) {
                try {
                    if (window.parent !== window && typeof window.parent.MatgateOpenShellTab === 'function') {
                        const setup = document.createElement('button');
                        setup.type = 'button';
                        setup.className = 'keys-setup';
                        setup.title = text.keyBarSetup;
                        setup.setAttribute('aria-label', text.keyBarSetup);
                        setup.innerHTML = '<svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.8l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-2.9 1.2V21a2 2 0 1 1-4 0v-.1a1.7 1.7 0 0 0-2.9-1.2l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1a1.7 1.7 0 0 0-1.2-2.9H3a2 2 0 1 1 0-4h.1a1.7 1.7 0 0 0 1.2-2.9l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1a1.7 1.7 0 0 0 2.9-1.2V3a2 2 0 1 1 4 0v.1a1.7 1.7 0 0 0 2.9 1.2l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1a1.7 1.7 0 0 0 1.2 2.9H21a2 2 0 1 1 0 4h-.1a1.7 1.7 0 0 0-1.5 1z"/></svg>';
                        setup.addEventListener('pointerdown', event => event.preventDefault());
                        setup.addEventListener('click', () => window.parent.MatgateOpenShellTab('/account?tab=keys', text.keyBarSetup));
                        keyBar.appendChild(setup);
                    }
                }
                catch {
                    // Not inside the shell.
                }
            }

            sink.addEventListener('focus', notifyShell);
            sink.addEventListener('blur', notifyShell);
            const keyboardButton = $('keyboard');
            keyboardButton.title = text.keyboard;
            keyboardButton.classList.toggle('hidden', !coarse);
            keyboardButton.addEventListener('click', () => {
                if (document.activeElement === sink) {
                    sink.blur();
                }
                else {
                    sink.focus({ preventScroll: true });
                }
            });

            const cadButton = $('cad');
            cadButton.title = text.cad;
            cadButton.addEventListener('click', () => send('screen.sas', {}));

            // ---- full screen: the whole screen for the picture, the bar comes down at the top edge ---------
            const bar = document.querySelector('.bar');
            const barHandle = $('handle');
            barHandle.title = text.showBar;
            let barTimer = 0;
            const showBar = () => {
                window.clearTimeout(barTimer);
                bar.classList.add('show');
            };
            const hideBarSoon = delay => {
                window.clearTimeout(barTimer);
                barTimer = window.setTimeout(() => {
                    // Not while a list of the bar is open.
                    if (!bar.contains(document.activeElement) || document.activeElement === document.body) {
                        bar.classList.remove('show');
                    }
                }, delay);
            };
            let edgeTimer = 0;
            window.addEventListener('pointermove', event => {
                if (!document.body.classList.contains('fs') || event.pointerType === 'touch') {
                    return;
                }
                if (event.clientY <= 2) {
                    if (!edgeTimer) {
                        edgeTimer = window.setTimeout(showBar, 250);
                    }
                }
                else {
                    window.clearTimeout(edgeTimer);
                    edgeTimer = 0;
                }
            });
            barHandle.addEventListener('pointerenter', showBar);
            barHandle.addEventListener('click', () => bar.classList.contains('show') ? bar.classList.remove('show') : showBar());
            bar.addEventListener('pointerenter', showBar);
            bar.addEventListener('pointerleave', () => hideBarSoon(900));
            bar.addEventListener('change', () => {
                sink.focus({ preventScroll: true });
                hideBarSoon(900);
            });
            document.addEventListener('fullscreenchange', () => {
                const full = !!document.fullscreenElement;
                document.body.classList.toggle('fs', full);
                bar.classList.remove('show');
                fullscreenButton.classList.toggle('on', full);
                if (!full) {
                    try {
                        navigator.keyboard?.unlock?.();
                    }
                    catch {
                    }
                }
                else {
                    // Once, so it is clear where the bar went.
                    showBar();
                    hideBarSoon(1600);
                }
                layout();
            });

            const fullscreenButton = $('fullscreen');
            fullscreenButton.title = text.fullscreen;
            fullscreenButton.classList.toggle('hidden', !document.fullscreenEnabled);
            fullscreenButton.addEventListener('click', async () => {
                if (document.fullscreenElement) {
                    await document.exitFullscreen();
                    return;
                }
                try {
                    await document.documentElement.requestFullscreen({ navigationUI: 'hide' });
                }
                catch {
                    return;
                }
                // In full screen the browser hands over keys it otherwise keeps (Esc, Ctrl+W, Alt+Tab, the Windows key).
                try {
                    await navigator.keyboard?.lock?.();
                }
                catch {
                }
                focusKeyboard();
            });

            // ---- clipboard: this device -> the machine ---------------------------------------------------
            const CHUNK = 192 * 1024;
            const uploadFiles = async (files, kind) => {
                const id = (crypto.randomUUID ? crypto.randomUUID() : '10000000-1000-4000-8000-100000000000'.replace(/[018]/g, c => (+c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> +c / 4).toString(16)));
                remoteClip = null;
                remoteFiles = null;
                paintClipFiles();
                setStatus(text.pasting);
                send('screen.clip.begin', { id, kind, paste: true, files: files.map(file => ({ name: file.name || 'Bild.png', size: file.size })) });
                for (let index = 0; index < files.length; index++) {
                    const file = files[index];
                    for (let offset = 0; offset < file.size; offset += CHUNK) {
                        const piece = new Uint8Array(await file.slice(offset, offset + CHUNK).arrayBuffer());
                        // Do not pile up more than a few megabytes in the socket: the picture shares it.
                        while (socket && socket.bufferedAmount > 4 * 1024 * 1024) {
                            await new Promise(resolve => setTimeout(resolve, 30));
                        }
                        send('screen.clip.chunk', { id, index, offset }, piece);
                    }
                }
                send('screen.clip.end', { id });
            };
            // A picture as a Windows bitmap (CF_DIB: header and pixels, bottom row first) - what RDP's clipboard carries.
            const toDib = async file => {
                const image = await createImageBitmap(file);
                const sheet = document.createElement('canvas');
                sheet.width = image.width;
                sheet.height = image.height;
                const pen = sheet.getContext('2d');
                pen.fillStyle = '#fff';
                pen.fillRect(0, 0, sheet.width, sheet.height);
                pen.drawImage(image, 0, 0);
                const pixels = pen.getImageData(0, 0, sheet.width, sheet.height).data;
                const dib = new Uint8Array(40 + pixels.length);
                const view = new DataView(dib.buffer);
                view.setUint32(0, 40, true);
                view.setInt32(4, sheet.width, true);
                view.setInt32(8, sheet.height, true);
                view.setUint16(12, 1, true);
                view.setUint16(14, 32, true);
                view.setUint32(20, pixels.length, true);
                for (let y = 0; y < sheet.height; y++) {
                    const from = (sheet.height - 1 - y) * sheet.width * 4;
                    const to = 40 + y * sheet.width * 4;
                    for (let x = 0; x < sheet.width * 4; x += 4) {
                        dib[to + x] = pixels[from + x + 2];
                        dib[to + x + 1] = pixels[from + x + 1];
                        dib[to + x + 2] = pixels[from + x];
                        dib[to + x + 3] = 255;
                    }
                }
                return new File([dib], 'image.dib', { type: 'application/octet-stream' });
            };
            document.addEventListener('paste', event => {
                const held = heldPaste;
                if (!held && document.activeElement !== sink) {
                    return;
                }
                event.preventDefault();
                if (held) {
                    window.clearTimeout(held.timer);
                    heldPaste = null;
                }
                const data = event.clipboardData;
                const files = data ? [...data.files] : [];
                // Copied on the machine and pasted there again: its clipboard has it already - with all this
                // device's clipboard cannot carry (files, formatting, a large table). Only Ctrl+V goes.
                if (remoteHas(data ? data.getData('text/plain') : '', files)) {
                    pasteThere(held);
                    return;
                }
                remoteClip = null;
                if (files.length) {
                    // One picture without a name of its own is a copied picture, not a copied file.
                    const picture = files.length === 1 && /^image\//.test(files[0].type) && /^image\.\w+$/i.test(files[0].name);
                    if (picture && clipImage === 'dib') {
                        toDib(files[0]).then(dib => uploadFiles([dib], 'image')).catch(() => setStatus(text.clipFailed, true));
                    }
                    else if (picture ? clipImage === 'none' : !clipFiles) {
                        setStatus(text.filesUnsupported, true);
                    }
                    else {
                        uploadFiles(files, picture ? 'image' : 'files');
                    }
                    return;
                }
                const plain = data ? data.getData('text/plain') : '';
                if (plain) {
                    setStatus(text.pasting);
                    send('screen.clip.set', { kind: 'text', paste: true }, encoder.encode(plain));
                    return;
                }
                if (held) {
                    heldPaste = held;
                    passPasteOn();
                }
            });

            // ---- clipboard: the machine -> this device ---------------------------------------------------
            // What was copied on the machine last, as long as the machine's clipboard still has it: its text
            // (null for files and pictures), whether that text is on this device's clipboard by now, and
            // whether this page has lost the focus since.
            let remoteClip = null;
            let remoteFiles = null;
            const sameText = (a, b) => a.replace(/\r\n/g, '\n') === b.replace(/\r\n/g, '\n');
            // Whether Ctrl+V is to paste what the machine has already. Text: as long as this device's
            // clipboard still holds that text (anything else there was copied here since), or while it has
            // not got there yet. Files and pictures: until this page has lost the focus - only then can
            // something else have been copied on this device.
            const remoteHas = (plain, files) => {
                if (!remoteClip) {
                    return false;
                }
                if (remoteClip.text === null) {
                    return !remoteClip.left;
                }
                if (files.length) {
                    return false;
                }
                if (plain && sameText(plain, remoteClip.text)) {
                    return true;
                }
                return !remoteClip.written && !remoteClip.left;
            };
            window.addEventListener('blur', () => {
                if (remoteClip) {
                    remoteClip.left = true;
                }
            });
            // Ctrl+V on the machine: V while Ctrl is held down here already, both otherwise.
            const pasteThere = held => {
                if (held) {
                    tapKey(held.scan);
                    return;
                }
                const ctrl = { s: 0x1d, e: false };
                key(ctrl, true);
                tapKey({ s: 0x2f, e: false });
                key(ctrl, false);
            };
            const clipFilesButton = $('clip-files');
            const paintClipFiles = () => {
                const count = remoteFiles ? (remoteFiles.files || []).length : 0;
                clipFilesButton.classList.toggle('hidden', !count);
                clipFilesButton.title = count ? text.clipFiles + ' (' + count + ')' : '';
                clipFilesButton.querySelector('span').textContent = count ? String(count) : '';
                if (!count) {
                    toast.classList.add('hidden');
                }
                notifyStats();
            };
            clipFilesButton.addEventListener('click', () => {
                if (!toast.classList.contains('hidden')) {
                    toast.classList.add('hidden');
                }
                else if (remoteFiles) {
                    showFiles(remoteFiles);
                }
            });
            let pendingClipboard = null;
            const writePendingClipboard = () => {
                const item = pendingClipboard;
                if (!item || !document.hasFocus() || !navigator.clipboard) {
                    return;
                }
                const write = item.kind === 'text'
                    ? navigator.clipboard.writeText(item.text)
                    : navigator.clipboard.write([new ClipboardItem({ 'image/png': item.blob })]);
                write.then(() => {
                    if (pendingClipboard === item) {
                        pendingClipboard = null;
                    }
                    if (remoteClip && item.kind === 'text' && remoteClip.text === item.text) {
                        remoteClip.written = true;
                    }
                    window.__screen.clipboard.push(item.kind === 'text' ? item.text : 'image');
                }).catch(() => {
                    // Needs a click or a key press here first (Safari), or focus: tried again then.
                });
            };
            window.addEventListener('focus', writePendingClipboard);
            stage.addEventListener('pointerdown', writePendingClipboard);
            const onRemoteClipboard = (data, payload) => {
                remoteClip = { text: data.kind === 'text' ? decoder.decode(payload) : null, left: !document.hasFocus(), written: false };
                remoteFiles = data.kind === 'files' ? data : null;
                paintClipFiles();
                if (data.kind === 'text') {
                    pendingClipboard = { kind: 'text', text: decoder.decode(payload) };
                    writePendingClipboard();
                }
                else if (data.kind === 'image' && data.format === 'bmp') {
                    // A browser's clipboard takes PNG only.
                    createImageBitmap(new Blob([payload], { type: 'image/bmp' })).then(image => {
                        const sheet = document.createElement('canvas');
                        sheet.width = image.width;
                        sheet.height = image.height;
                        sheet.getContext('2d').drawImage(image, 0, 0);
                        sheet.toBlob(blob => {
                            if (blob) {
                                pendingClipboard = { kind: 'image', blob };
                                writePendingClipboard();
                            }
                        }, 'image/png');
                    }).catch(() => {
                    });
                }
                else if (data.kind === 'image') {
                    pendingClipboard = { kind: 'image', blob: new Blob([payload], { type: 'image/png' }) };
                    writePendingClipboard();
                }
                // Files: nothing comes down by itself - the bar's button (in the shell its clipboard button)
                // lists them for download.
            };
            const escapeHtml = value => String(value).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
            const size = bytes => bytes < 1024 ? bytes + ' B' : bytes < 1048576 ? (bytes / 1024).toFixed(0) + ' KB' : (bytes / 1048576).toFixed(1) + ' MB';
            // Files copied on the machine: a browser cannot put files on a clipboard, so they are offered for download.
            const showFiles = data => {
                const rows = (data.files || []).map((file, index) => {
                    const link = `${base}/screen-clip?` + new URLSearchParams({ session, token: data.token, index: String(index) });
                    return `<li><span>${escapeHtml(file.name)}</span>${file.folder
                        ? `<span class="muted">${escapeHtml(text.folder)}</span>`
                        : `<a href="${link}" download="${escapeHtml(file.name)}" data-download>${escapeHtml(text.download)} (${size(file.size)})</a>`}</li>`;
                }).join('');
                toast.innerHTML = `<strong>${escapeHtml(text.clipFiles)}</strong><ul>${rows}</ul><button type="button" data-close>${escapeHtml(text.close)}</button>`;
                toast.classList.remove('hidden');
                toast.querySelector('[data-close]').addEventListener('click', () => toast.classList.add('hidden'));
                toast.querySelectorAll('[data-download]').forEach(link => link.addEventListener('click', () => window.__screen.downloads.push(link.getAttribute('download'))));
            };

            // ---- the microphone -------------------------------------------------------------------------
            // This device's microphone as a microphone of the machine (an agent that has a virtual audio
            // cable to play it into). 20 ms packets, 48 kHz mono: Opus where this browser encodes it, plain
            // 16-bit samples otherwise.
            const micButton = $('mic');
            const MIC_ON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="9" y="2" width="6" height="12" rx="3"/><path d="M5 10a7 7 0 0 0 14 0"/><path d="M12 17v5"/></svg>';
            const MIC_OFF = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 9v2a3 3 0 0 0 5 2.2M15 9.3V5a3 3 0 0 0-5.7-1.3"/><path d="M5 10a7 7 0 0 0 11 5.7M19 10a7 7 0 0 1-.6 2.8"/><path d="M12 17v5"/><path d="m3 3 18 18"/></svg>';
            let micAvailability = '';
            let micOn = false;
            let micStarting = false;
            let micStream = null;
            let micContext = null;
            let micNode = null;
            let micEncoder = null;
            let micStamp = 0;
            window.__screen.mic = { packets: 0, codec: '' };
            const paintMic = () => {
                micButton.classList.toggle('hidden', kind !== 'agent' || micAvailability === '');
                micButton.innerHTML = micOn ? MIC_ON : MIC_OFF;
                micButton.classList.toggle('on', micOn);
                micButton.title = micOn ? text.micOff : text.micOn;
                notifyShell();
            };
            const stopMic = tell => {
                if (tell && micOn) {
                    send('screen.mic', { state: 'off' });
                }
                micOn = false;
                try {
                    micNode && micNode.disconnect();
                    micStream && micStream.getTracks().forEach(track => track.stop());
                    micEncoder && micEncoder.state !== 'closed' && micEncoder.close();
                    micContext && micContext.close();
                }
                catch {
                    // Whatever was half open is gone with the page.
                }
                micNode = null;
                micStream = null;
                micEncoder = null;
                micContext = null;
                paintMic();
            };
            const startMic = async () => {
                if (micOn || micStarting || kind !== 'agent') {
                    return;
                }
                if (micAvailability !== 'ok') {
                    setStatus(micAvailability === 'off' ? text.micSwitchedOff : text.micNoDevice, true);
                    return;
                }
                if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
                    // Browsers hand out the microphone to pages they reached securely only.
                    setStatus(text.micUnsupported, true);
                    return;
                }
                micStarting = true;
                try {
                    micStream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 } });
                    micContext = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: 48000 });
                    let opus = false;
                    try {
                        opus = 'AudioEncoder' in window && 'AudioData' in window
                            && (await AudioEncoder.isConfigSupported({ codec: 'opus', sampleRate: 48000, numberOfChannels: 1, bitrate: 32000 })).supported;
                    }
                    catch {
                        opus = false;
                    }
                    if (opus) {
                        micEncoder = new AudioEncoder({
                            output: chunk => {
                                const bytes = new Uint8Array(chunk.byteLength);
                                chunk.copyTo(bytes);
                                window.__screen.mic.packets++;
                                send('screen.mic', { codec: 'opus' }, bytes);
                            },
                            error: () => stopMic(true),
                        });
                        micEncoder.configure({ codec: 'opus', sampleRate: 48000, numberOfChannels: 1, bitrate: 32000 });
                    }
                    window.__screen.mic.codec = opus ? 'opus' : 'pcm';

                    // The samples in pieces of 20 ms, whatever size the browser hands them out in.
                    const frame = new Float32Array(960);
                    let filled = 0;
                    const take = samples => {
                        if (!micOn) {
                            return;
                        }
                        for (let i = 0; i < samples.length; i++) {
                            frame[filled++] = samples[i];
                            if (filled < frame.length) {
                                continue;
                            }
                            filled = 0;
                            if (micEncoder && micEncoder.state === 'configured') {
                                micEncoder.encode(new AudioData({ format: 'f32', sampleRate: 48000, numberOfFrames: frame.length, numberOfChannels: 1, timestamp: micStamp, data: frame.slice() }));
                                micStamp += 20000;
                            }
                            else {
                                const pcm = new Int16Array(frame.length);
                                for (let n = 0; n < frame.length; n++) {
                                    pcm[n] = Math.max(-32768, Math.min(32767, Math.round(frame[n] * 32767)));
                                }
                                window.__screen.mic.packets++;
                                send('screen.mic', { codec: 'pcm' }, new Uint8Array(pcm.buffer));
                            }
                        }
                    };
                    const source = micContext.createMediaStreamSource(micStream);
                    const worklet = 'class MatgateMic extends AudioWorkletProcessor { process(inputs) { const channel = inputs[0] && inputs[0][0]; if (channel) { this.port.postMessage(channel.slice(0)); } return true; } } registerProcessor("matgate-mic", MatgateMic);';
                    const address = URL.createObjectURL(new Blob([worklet], { type: 'application/javascript' }));
                    try {
                        await micContext.audioWorklet.addModule(address);
                    }
                    finally {
                        URL.revokeObjectURL(address);
                    }
                    micNode = new AudioWorkletNode(micContext, 'matgate-mic', { numberOfInputs: 1, numberOfOutputs: 0 });
                    micNode.port.onmessage = event => take(event.data);
                    source.connect(micNode);
                    micOn = true;
                    send('screen.mic', { state: 'on' });
                    setStatus(text.micStarting);
                }
                catch (error) {
                    stopMic(false);
                    setStatus(error && (error.name === 'NotAllowedError' || error.name === 'SecurityError') ? text.micDenied : text.micFailed, true);
                }
                finally {
                    micStarting = false;
                    paintMic();
                }
            };
            // The machine says where the voice goes - or that it has nowhere to put it.
            const onMicAnswer = data => {
                if (data.state === 'on') {
                    setStatus(text.micPlaying.replace('{device}', data.device || ''));
                }
                else if (data.state === 'failed') {
                    micAvailability = data.reason === 'off' ? 'off' : 'nodevice';
                    stopMic(false);
                    setStatus(data.reason === 'off' ? text.micSwitchedOff : text.micNoDevice, true);
                }
            };
            micButton.addEventListener('click', () => micOn ? stopMic(true) : startMic());

            // ---- game controllers ------------------------------------------------------------------------
            // This device's controllers as Xbox controllers of the machine (an agent with the ViGEmBus
            // driver). Their state is read with every picture the browser draws and sent when it changed.
            let padAvailability = '';
            const padSlots = new Map();
            const padSent = new Map();
            let padFrame = 0;
            let padHinted = false;
            window.__screen.pads = { sent: 0, rumble: [] };
            // The browser's "standard" layout, button by button, in the bits of an Xbox controller.
            const PAD_BITS = [0x1000, 0x2000, 0x4000, 0x8000, 0x0100, 0x0200, 0, 0, 0x0020, 0x0010, 0x0040, 0x0080, 0x0001, 0x0002, 0x0004, 0x0008, 0x0400];
            const stick = value => {
                const dead = Math.abs(value) < 0.06 ? 0 : value;
                return Math.max(-32768, Math.min(32767, Math.round(dead * 32767)));
            };
            const readPads = () => {
                try {
                    return navigator.getGamepads ? [...navigator.getGamepads()].filter(pad => pad && pad.connected) : [];
                }
                catch {
                    return [];
                }
            };
            const sendPad = (slot, state) => {
                const packed = state.join(',');
                if (padSent.get(slot) === packed) {
                    return;
                }
                padSent.set(slot, packed);
                window.__screen.pads.sent++;
                send('screen.pad', { i: slot, b: state[0], lt: state[1], rt: state[2], lx: state[3], ly: state[4], rx: state[5], ry: state[6] });
            };
            const pollPads = () => {
                padFrame = 0;
                if (padAvailability !== 'ok' || ended) {
                    return;
                }
                const seen = new Set();
                for (const pad of readPads()) {
                    if (!padSlots.has(pad.index)) {
                        const free = [0, 1, 2, 3].find(slot => ![...padSlots.values()].includes(slot));
                        if (free === undefined) {
                            continue;
                        }
                        padSlots.set(pad.index, free);
                        setStatus(text.padConnected.replace('{n}', String(free + 1)));
                        notifyShell();
                    }
                    seen.add(pad.index);
                    let bits = 0;
                    pad.buttons.forEach((button, index) => {
                        if (PAD_BITS[index] && (button.pressed || button.value > 0.5)) {
                            bits |= PAD_BITS[index];
                        }
                    });
                    const trigger = index => Math.round(Math.max(0, Math.min(1, pad.buttons[index] ? pad.buttons[index].value : 0)) * 255);
                    // Up is positive for an Xbox controller, negative for the browser.
                    sendPad(padSlots.get(pad.index), [bits, trigger(6), trigger(7), stick(pad.axes[0] || 0), stick(-(pad.axes[1] || 0)), stick(pad.axes[2] || 0), stick(-(pad.axes[3] || 0))]);
                }
                for (const [index, slot] of [...padSlots]) {
                    if (!seen.has(index)) {
                        padSlots.delete(index);
                        padSent.delete(slot);
                        send('screen.pad', { i: slot, gone: true });
                        notifyShell();
                    }
                }
                if (padSlots.size || readPads().length) {
                    padFrame = requestAnimationFrame(pollPads);
                }
            };
            const watchPads = () => {
                if (kind !== 'agent' || !readPads().length) {
                    return;
                }
                if (padAvailability === 'ok') {
                    if (!padFrame) {
                        padFrame = requestAnimationFrame(pollPads);
                    }
                }
                else if (padAvailability && !padHinted) {
                    // Said once: a controller is there, and why the machine does not get it.
                    padHinted = true;
                    setStatus(padAvailability === 'off' ? text.padSwitchedOff : text.padNoDriver, true);
                }
            };
            // A page nobody looks at gets no more pictures drawn, so nothing would be read: whatever is held
            // is let go, or a stick would stay pushed for as long as the tab is in the background.
            const restPads = () => {
                for (const slot of padSlots.values()) {
                    sendPad(slot, [0, 0, 0, 0, 0, 0, 0]);
                }
            };
            const onRumble = data => {
                window.__screen.pads.rumble.push([data.i, data.large, data.small]);
                const entry = [...padSlots].find(([, slot]) => slot === data.i);
                const pad = entry ? readPads().find(candidate => candidate.index === entry[0]) : null;
                const motor = pad && pad.vibrationActuator;
                if (!motor || typeof motor.playEffect !== 'function') {
                    return;
                }
                try {
                    if (!data.large && !data.small && typeof motor.reset === 'function') {
                        motor.reset();
                    }
                    else {
                        motor.playEffect('dual-rumble', { duration: 3000, strongMagnitude: (data.large || 0) / 255, weakMagnitude: (data.small || 0) / 255 });
                    }
                }
                catch {
                    // A controller without motors.
                }
            };
            window.addEventListener('gamepadconnected', watchPads);
            window.addEventListener('gamepaddisconnected', () => {
                if (!padFrame && padSlots.size) {
                    pollPads();
                }
            });
            document.addEventListener('visibilitychange', () => document.hidden ? restPads() : watchPads());
            window.addEventListener('blur', restPads);
            window.addEventListener('focus', watchPads);
            // The machine has said what it takes (when the session opens, and again after a reconnect).
            const onDevicesKnown = () => {
                padSent.clear();
                padHinted = false;
                watchPads();
                if (micOn) {
                    // A session that was opened anew does not know of the microphone yet.
                    send('screen.mic', { state: 'on' });
                }
                paintMic();
            };

            // ---- sound ----------------------------------------------------------------------------------
            const soundButton = $('sound');
            // Sound is on unless it was switched off - except in the fastest response: there it is off unless it
            // was switched on there. Plain sound takes a megabit and a half of the same line as the pictures.
            const soundKey = () => fastResponse() ? 'matgate.screen.sound.fast' : 'matgate.screen.sound';
            const soundPreferred = () => fastResponse()
                ? localStorage.getItem(soundKey()) === 'on'
                : localStorage.getItem(soundKey()) !== 'off';
            let soundWanted = soundPreferred();
            let soundUnlocked = false;
            let audioContext = null;
            let audioDecoder = null;
            let nextTime = 0;
            let audioStamp = 0;
            const SPEAKER_ON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M11 5 6 9H3v6h3l5 4z"/><path d="M15.5 8.5a5 5 0 0 1 0 7M18.5 5.5a9 9 0 0 1 0 13"/></svg>';
            const SPEAKER_OFF = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M11 5 6 9H3v6h3l5 4z"/><path d="m22 9-6 6M16 9l6 6"/></svg>';
            const paintSound = () => {
                const playing = !!audioContext;
                soundButton.innerHTML = playing ? SPEAKER_ON : SPEAKER_OFF;
                soundButton.classList.toggle('on', playing);
                soundButton.title = playing ? text.soundOff : soundWanted ? text.soundBlocked : text.soundOn;
                notifyShell();
            };
            const play = (left, right) => {
                const buffer = audioContext.createBuffer(2, left.length, 48000);
                buffer.copyToChannel(left, 0);
                buffer.copyToChannel(right, 1);
                const source = audioContext.createBufferSource();
                source.buffer = buffer;
                source.connect(audioContext.destination);
                const now = audioContext.currentTime;
                // A small cushion against jitter; a growing lag is cut back.
                if (nextTime < now + 0.01 || nextTime > now + 0.25) {
                    nextTime = now + 0.06;
                }
                source.start(nextTime);
                nextTime += buffer.duration;
                window.__screen.audio++;
            };
            const startSound = async () => {
                if (audioContext || !socket || socket.readyState !== WebSocket.OPEN) {
                    return;
                }
                audioContext = new AudioContext({ sampleRate: 48000, latencyHint: 'interactive' });
                let opus = false;
                try {
                    opus = 'AudioDecoder' in window && (await AudioDecoder.isConfigSupported({ codec: 'opus', sampleRate: 48000, numberOfChannels: 2 })).supported;
                }
                catch {
                }
                if (opus) {
                    audioDecoder = new AudioDecoder({
                        output: data => {
                            if (!audioContext) {
                                data.close();
                                return;
                            }
                            const frames = data.numberOfFrames;
                            const left = new Float32Array(frames);
                            const right = new Float32Array(frames);
                            data.copyTo(left, { planeIndex: 0, format: 'f32-planar' });
                            data.copyTo(right, { planeIndex: data.numberOfChannels > 1 ? 1 : 0, format: 'f32-planar' });
                            data.close();
                            play(left, right);
                        },
                        error: () => {
                        },
                    });
                    audioDecoder.configure({ codec: 'opus', sampleRate: 48000, numberOfChannels: 2 });
                }
                send('screen.audio', { on: true, codec: opus ? 'opus' : 'pcm' });
                paintSound();
            };
            const stopSound = tell => {
                if (tell) {
                    send('screen.audio', { on: false });
                }
                try {
                    audioDecoder && audioDecoder.state !== 'closed' && audioDecoder.close();
                }
                catch {
                }
                audioDecoder = null;
                audioContext && audioContext.close();
                audioContext = null;
                paintSound();
            };
            const onAudio = (data, payload) => {
                if (!audioContext) {
                    return;
                }
                if (data.codec === 'opus') {
                    if (audioDecoder && audioDecoder.state === 'configured') {
                        audioStamp += 20000;
                        audioDecoder.decode(new EncodedAudioChunk({ type: 'key', timestamp: audioStamp, data: payload }));
                    }
                    return;
                }
                const samples = new Int16Array(payload.buffer.slice(payload.byteOffset, payload.byteOffset + payload.byteLength));
                const left = new Float32Array(samples.length / 2);
                const right = new Float32Array(samples.length / 2);
                for (let i = 0; i < left.length; i++) {
                    left[i] = samples[i * 2] / 32768;
                    right[i] = samples[i * 2 + 1] / 32768;
                }
                play(left, right);
            };
            // A browser plays sound only after a click or key press on the page.
            const unlockSound = () => {
                if (soundUnlocked) {
                    return;
                }
                soundUnlocked = true;
                if (soundWanted) {
                    startSound();
                }
            };
            soundButton.addEventListener('click', () => {
                soundUnlocked = true;
                if (audioContext) {
                    soundWanted = false;
                    stopSound(true);
                }
                else {
                    soundWanted = true;
                    startSound();
                }
                localStorage.setItem(soundKey(), soundWanted ? 'on' : 'off');
                paintSound();
            });
            // Into the fastest response or out of it: the sound that is wanted there.
            const followSound = () => {
                const wanted = soundPreferred();
                if (wanted === soundWanted) {
                    return;
                }
                soundWanted = wanted;
                if (!wanted && audioContext) {
                    stopSound(true);
                }
                else if (wanted && soundUnlocked) {
                    startSound();
                }
                paintSound();
            };
            paintSound();

            // ---- the machine's windows: a list to switch by, and one window as the whole picture ----------
            // What Alt+Tab is on the machine itself. An agent that does not answer the first question (an
            // older one) offers nothing; RDP and VNC have no such list.
            const windowsPanel = $('windows');
            const windowsList = $('windows-list');
            const windowsOnly = $('windows-only');
            const windowsButton = $('windows-button');
            let windowList = [];
            let windowOnly = '';
            let canWindows = false;
            let windowsTimer = 0;
            $('windows-title').textContent = text.windows;
            $('windows-only-text').textContent = text.onlyWindow;
            $('windows-only-hint').textContent = text.onlyWindowHint;
            $('windows-close').title = text.close;
            windowsButton.title = text.windows;
            windowsOnly.checked = localStorage.getItem('matgate.screen.window.only') === '1';
            const windowsOpen = () => !windowsPanel.classList.contains('hidden');
            const renderWindows = () => {
                const row = (id, title, note, on) => {
                    const item = document.createElement('button');
                    item.type = 'button';
                    item.className = 'windows-row' + (on ? ' on' : '');
                    item.dataset.id = id;
                    const name = document.createElement('span');
                    name.className = 'windows-name';
                    name.textContent = title;
                    const detail = document.createElement('span');
                    detail.className = 'windows-note';
                    detail.textContent = note;
                    item.append(name, detail);
                    return item;
                };
                const rows = [row('0', text.wholeScreen, '', !windowOnly)];
                windowList.forEach(item => {
                    const notes = [item.app, item.minimized ? text.minimized : item.active ? text.frontWindow : ''].filter(Boolean);
                    rows.push(row(item.id, item.title, notes.join(' · '), item.id === windowOnly));
                });
                windowsList.replaceChildren(...rows);
            };
            const closeWindows = () => {
                windowsPanel.classList.add('hidden');
                window.clearInterval(windowsTimer);
                notifyShell();
                if (!coarse) {
                    sink.focus({ preventScroll: true });
                }
            };
            const openWindows = () => {
                send('screen.windows', {});
                renderWindows();
                windowsPanel.classList.remove('hidden');
                // Windows open and close on the machine while the list is up.
                window.clearInterval(windowsTimer);
                windowsTimer = window.setInterval(() => send('screen.windows', {}), 2000);
                notifyShell();
            };
            const toggleWindows = () => windowsOpen() ? closeWindows() : openWindows();
            const showWindow = (id, only) => {
                // Nothing may stay pressed in the window that is left.
                releaseAll();
                send('screen.window', { id: String(id), only: !!only });
            };
            windowsList.addEventListener('click', event => {
                const item = event.target.closest('.windows-row');
                if (!item) {
                    return;
                }
                showWindow(item.dataset.id, item.dataset.id !== '0' && windowsOnly.checked);
                closeWindows();
            });
            windowsOnly.addEventListener('change', () => {
                localStorage.setItem('matgate.screen.window.only', windowsOnly.checked ? '1' : '0');
                if (!windowsOnly.checked && windowOnly) {
                    showWindow('0', false);
                }
                else if (windowsOnly.checked && !windowOnly) {
                    // The window in front is the one meant.
                    const front = windowList.find(item => item.active && !item.minimized);
                    if (front) {
                        showWindow(front.id, true);
                    }
                }
            });
            $('windows-close').addEventListener('click', closeWindows);
            windowsButton.addEventListener('click', toggleWindows);
            // Beside the list is "close".
            windowsPanel.addEventListener('pointerdown', event => {
                if (event.target === windowsPanel) {
                    closeWindows();
                }
            });
            windowsPanel.addEventListener('keydown', event => {
                if (event.key === 'Escape') {
                    event.preventDefault();
                    event.stopPropagation();
                    closeWindows();
                }
            });
            const onWindows = data => {
                windowList = data.windows || [];
                windowOnly = data.only || '';
                if (!canWindows) {
                    canWindows = true;
                    windowsButton.classList.remove('hidden');
                }
                windowsButton.classList.toggle('on', !!windowOnly);
                if (windowsOpen()) {
                    renderWindows();
                }
                notifyShell();
            };

            // ---- the session's numbers in the picture (an option) ----------------------------------------
            // What the machine sends a second and what this browser has shown of it, the way there and back,
            // the data rate, the size of the picture and what it costs to make one. The shell's status bar has
            // some of this on a computer; a phone has no such bar, and in full screen nobody has.
            const perfBox = $('perf');
            const perfText = perfBox.querySelector('.perf-text');
            const perfGraph = perfBox.querySelector('.perf-graph');
            const perfLegend = perfBox.querySelector('.perf-legend');
            let perfOn = localStorage.getItem('matgate.screen.perf') === '1';
            const perfSizes = ['small', 'medium', 'large'];
            let perfSize = perfSizes.indexOf(localStorage.getItem('matgate.screen.perfSize')) >= 0 ? localStorage.getItem('matgate.screen.perfSize') : 'medium';
            const sizePerf = () => perfSizes.forEach(size => perfBox.classList.toggle('size-' + size, size === perfSize));
            sizePerf();
            // The last minute of numbers (one sample per stats message, about a second each) - for the graph here
            // and the one in the shell's status bar.
            const perfHistory = [];
            const historyLength = 60;
            const rememberStats = data => {
                perfHistory.push({ fps: data.fps ?? null, shown: shownFps, rtt: data.rtt ?? null, kbps: data.kbps ?? null });
                if (perfHistory.length > historyLength) {
                    perfHistory.splice(0, perfHistory.length - historyLength);
                }
            };
            const graphColours = { fps: '#3ecf8e', rtt: '#f0b429', kbps: 'rgba(140, 170, 255, .35)' };
            // Frames a second as a line against the limit, the latency as a second line on its own scale, the
            // data rate as a faint area beneath both.
            const drawHistory = (canvasEl, history, colours, limit) => {
                const ratio = window.devicePixelRatio || 1;
                const width = Math.max(1, Math.round(canvasEl.clientWidth * ratio));
                const height = Math.max(1, Math.round(canvasEl.clientHeight * ratio));
                if (canvasEl.width !== width || canvasEl.height !== height) {
                    canvasEl.width = width;
                    canvasEl.height = height;
                }
                const g = canvasEl.getContext('2d');
                g.clearRect(0, 0, width, height);
                if (!history.length) {
                    return;
                }
                const step = width / Math.max(1, historyLength - 1);
                const x = index => width - (history.length - 1 - index) * step;
                const top = 2 * ratio;
                const usable = height - top - ratio;
                const series = (key, max) => history.map((sample, index) => sample[key] == null ? null : [x(index), height - ratio - Math.min(1, sample[key] / max) * usable]);
                const maxOf = key => history.reduce((most, sample) => sample[key] == null ? most : Math.max(most, sample[key]), 0);
                // A few faint lines across, so an empty minute still reads as a graph.
                if (!colours.spark) {
                    g.fillStyle = colours.grid || 'rgba(127, 127, 127, .18)';
                    [0, .5, 1].forEach(part => g.fillRect(0, Math.round(top + part * (usable - ratio)), width, ratio));
                }
                const rates = series('kbps', Math.max(1, maxOf('kbps')));
                g.fillStyle = colours.kbps;
                g.globalAlpha = colours.kbpsAlpha ?? 1;
                g.beginPath();
                let open = false;
                rates.forEach((point, index) => {
                    if (!point) {
                        return;
                    }
                    if (!open) {
                        g.moveTo(point[0], height);
                        open = true;
                    }
                    g.lineTo(point[0], point[1]);
                    if (index === rates.length - 1 || !rates[index + 1]) {
                        g.lineTo(point[0], height);
                    }
                });
                if (g.globalAlpha > 0) {
                    g.fill();
                }
                g.globalAlpha = 1;
                // The small one in the bar: a faint floor across its width, so a quiet minute still reads as one.
                if (colours.spark) {
                    g.fillStyle = colours.fps;
                    g.globalAlpha = .25;
                    g.fillRect(0, height - ratio, width, ratio);
                    g.globalAlpha = 1;
                }
                const line = (points, colour) => {
                    g.strokeStyle = colour;
                    g.lineWidth = 1.5 * ratio;
                    g.lineJoin = 'round';
                    g.beginPath();
                    let drawing = false;
                    points.forEach(point => {
                        if (!point) {
                            drawing = false;
                            return;
                        }
                        drawing ? g.lineTo(point[0], point[1]) : g.moveTo(point[0], point[1]);
                        drawing = true;
                    });
                    g.stroke();
                };
                line(series('rtt', Math.max(100, maxOf('rtt') * 1.15)), colours.rtt);
                line(series('fps', Math.max(limit || 0, maxOf('fps'), 30)), colours.fps);
            };
            const paintGraph = data => {
                if (!perfOn || perfSize !== 'large') {
                    return;
                }
                drawHistory(perfGraph, perfHistory, graphColours, data.fpsLimit);
                const latest = perfHistory[perfHistory.length - 1] || {};
                const entry = (colour, label, value) => {
                    const item = document.createElement('span');
                    const swatch = document.createElement('i');
                    swatch.style.background = colour;
                    item.append(swatch, label + (value ? ' ' + value : ''));
                    return item;
                };
                const parts = [entry(graphColours.fps, text.graphFps, latest.fps != null ? String(Math.round(latest.fps)) : '')];
                if (perfHistory.some(sample => sample.rtt != null)) {
                    parts.push(entry(graphColours.rtt, text.graphLatency, latest.rtt != null ? Math.round(latest.rtt) + ' ms' : ''));
                }
                perfLegend.replaceChildren(...parts);
            };
            const perfPlaces = ['top-left', 'top-right', 'bottom-left', 'bottom-right'];
            let perfCorner = perfPlaces.indexOf(localStorage.getItem('matgate.screen.perfAt')) >= 0 ? localStorage.getItem('matgate.screen.perfAt') : 'top-left';
            const placePerf = () => perfPlaces.forEach(place => perfBox.classList.toggle('at-' + place, place === perfCorner));
            placePerf();
            const setPerfPosition = place => {
                if (perfPlaces.indexOf(place) < 0) {
                    return;
                }
                perfCorner = place;
                localStorage.setItem('matgate.screen.perfAt', place);
                placePerf();
                notifyShell();
            };
            let perfFrames = window.__screen.frames;
            let perfAt = performance.now();
            // Pictures shown here a second - next to what the machine sends - for the shell's status bar.
            let shownFrames = window.__screen.frames;
            let shownAt = performance.now();
            let shownFps = null;
            const countShown = () => {
                const now = performance.now();
                shownFps = Math.round((window.__screen.frames - shownFrames) * 1000 / Math.max(1, now - shownAt));
                shownFrames = window.__screen.frames;
                shownAt = now;
            };
            const paintPerf = data => {
                if (!perfOn) {
                    return;
                }
                const now = performance.now();
                const shownRate = Math.round((window.__screen.frames - perfFrames) * 1000 / Math.max(1, now - perfAt));
                perfFrames = window.__screen.frames;
                perfAt = now;
                const rate = data.kbps == null ? '' : data.kbps >= 1000 ? (data.kbps / 1000).toFixed(1) + ' Mbit/s' : data.kbps + ' kbit/s';
                if (perfSize === 'small') {
                    perfText.textContent = [
                        (data.fps != null ? Math.round(data.fps) : '-') + ' ' + text.fps,
                        data.rtt != null ? Math.round(data.rtt) + ' ms' : '',
                    ].filter(Boolean).join('  ');
                    return;
                }
                const first = [
                    (data.fps != null ? Math.round(data.fps) : '-') + '/' + shownRate + ' ' + text.fps,
                    data.rtt != null ? Math.round(data.rtt) + ' ms' : '',
                    rate,
                ].filter(Boolean).join('  ');
                const second = [
                    canvas.width + '×' + canvas.height,
                    resolution === 'auto' ? scale + ' %' : '',
                    data.colours > 0 && data.colours < 24 ? text.colourBits.replace('{bits}', data.colours) : '',
                    data.encoder || '',
                    data.agentMs != null ? data.agentMs + ' ms' : '',
                ].filter(Boolean).join('  ');
                perfText.textContent = first + '\n' + second;
                paintGraph(data);
            };
            const setPerfSize = size => {
                if (perfSizes.indexOf(size) < 0) {
                    return;
                }
                perfSize = size;
                localStorage.setItem('matgate.screen.perfSize', size);
                sizePerf();
                if (perfOn && window.__screen.stats) {
                    paintPerf(window.__screen.stats);
                }
                notifyShell();
            };
            const setPerf = on => {
                perfOn = !!on;
                localStorage.setItem('matgate.screen.perf', perfOn ? '1' : '0');
                perfBox.classList.toggle('hidden', !perfOn);
                perfFrames = window.__screen.frames;
                perfAt = performance.now();
                if (perfOn) {
                    perfText.textContent = text.perfWaiting;
                    if (window.__screen.stats) {
                        paintPerf(window.__screen.stats);
                    }
                }
                notifyShell();
            };
            perfBox.classList.toggle('hidden', !perfOn);

            const optionList = select => [...select.options].map(option => ({
                value: option.value,
                label: option.textContent,
                active: option.selected,
                title: option.dataset.title || '',
                hint: option.dataset.hint || '',
            }));
            window.MatgateScreen = {
                state: () => ({
                    status: statusLine.textContent,
                    statusBad: statusLine.classList.contains('bad'),
                    stats: statsLine.textContent,
                    statsDetail: statsLine.title,
                    // The numbers behind them, for the status bar's details.
                    metrics: window.__screen.stats && statsLine.textContent ? Object.assign({}, window.__screen.stats, {
                        shown: shownFps,
                        width: canvas.width,
                        height: canvas.height,
                        scale: resolution === 'auto' && resizable ? scale : null,
                    }) : null,
                    resolution,
                    resolutionLabel: resolutionSelect.selectedOptions[0] ? resolutionSelect.selectedOptions[0].textContent : '',
                    resolutionOptions: optionList(resolutionSelect),
                    monitors: optionList(monitorSelect),
                    qualities: optionList(qualitySelect),
                    // What the settings fix for every new session ('' where each device remembers its own).
                    qualityDefault: qualityFixed ? quality : '',
                    sound: !!audioContext,
                    canSound,
                    mic: micOn,
                    canMic: kind === 'agent' && micAvailability !== '',
                    micAvailability,
                    pads: padSlots.size,
                    padAvailability,
                    keyboardOpen: coarse && document.activeElement === sink,
                    keyBarOpen: keyBar.classList.contains('open'),
                    scale,
                    fit: fitSize(),
                    // False where the machine keeps its own size (a Mac): no sizes to choose, the picture follows the window.
                    resizable,
                    keyboardResize,
                    keyboardInset,
                    perf: perfOn,
                    perfAt: perfCorner,
                    perfSize,
                    history: perfHistory.slice(),
                    touch: coarse,
                    canWindows,
                    windowsOpen: windowsOpen(),
                    windowOnly,
                    windows: windowList,
                    pointerMode,
                    kind,
                    texts: {
                        monitor: text.monitor,
                        quality: text.quality,
                        qualityNoteDevice: text.qualityNoteDevice,
                        qualityNoteFixed: text.qualityNoteFixed,
                        qualityForAll: text.qualityForAll,
                        qualityChange: text.qualityChange,
                        target: kind === 'agent' ? text.target : 'Matgate',
                        scale: text.scale,
                        remoteSize: text.resolution,
                        keyboardResize: text.keyboardResize,
                        keyboardResizeHint: text.keyboardResizeHint,
                        fixedSizes: text.fixedSizes,
                        notResizable: text.notResizable,
                        perf: text.perf,
                        perfHint: text.perfHint,
                        perfPosition: text.perfPosition,
                        perfPlaces: [text.perfTopLeft, text.perfTopRight, text.perfBottomLeft, text.perfBottomRight],
                        perfSize: text.perfSize,
                        perfSizes: [text.perfSmall, text.perfMedium, text.perfLarge],
                        perfSizeHint: text.perfSizeHint,
                        graphFps: text.graphFps,
                        graphLatency: text.graphLatency,
                    },
                }),
                setPerfPosition,
                setPerfSize,
                // The last minute as a graph on a canvas of the caller's (the status bar's details).
                drawHistory: (target, colours) => drawHistory(target, perfHistory, Object.assign({}, graphColours, colours || {}), window.__screen.stats ? window.__screen.stats.fpsLimit : 0),
                setResolution: value => {
                    resolutionSelect.value = value;
                    resolutionSelect.dispatchEvent(new Event('change'));
                    notifyShell();
                },
                // A scale belongs to "fit to window": choosing one chooses that as well.
                setScale: value => {
                    scale = clampScale(value);
                    localStorage.setItem(scaleKey, String(scale));
                    resolution = 'auto';
                    resolutionSelect.value = 'auto';
                    localStorage.setItem(resolutionKey, resolution);
                    sendResolution(true);
                    notifyShell();
                },
                // What the machine would be asked for at this scale - for a control that shows it before it is set.
                fitAt: value => {
                    const now = fitSize();
                    const factor = clampScale(value) / scale;
                    return { fitWidth: Math.round(now.fitWidth / factor), fitHeight: Math.round(now.fitHeight / factor) };
                },
                setPerf,
                setKeyboardResize: on => {
                    keyboardResize = !!on;
                    localStorage.setItem('matgate.screen.keyboard.resize', keyboardResize ? '1' : '0');
                    layout();
                    if (resolution === 'auto') {
                        sendResolution(true);
                    }
                    notifyShell();
                },
                setMonitor: value => chooseMonitor(value),
                nextMonitor: () => nextMonitor(1),
                setQuality: value => {
                    qualitySelect.value = value;
                    qualitySelect.dispatchEvent(new Event('change'));
                },
                toggleSound: () => soundButton.click(),
                toggleMic: () => micButton.click(),
                rightClick: () => clickAtCursor(2),
                toggleKeyboard: () => keyboardButton.click(),
                toggleKeyBar: () => {
                    keyBar.classList.toggle('open');
                    notifyShell();
                },
                pasteText: value => {
                    remoteClip = null;
                    setStatus(text.pasting);
                    send('screen.clip.set', { kind: 'text', paste: true }, encoder.encode(value));
                },
                // Files from the shell (the clipboard button of its status bar): onto the machine's clipboard as
                // real files, and pasted there. False where this session cannot take files (VNC).
                canPasteFiles: () => clipFiles,
                // Files copied on the machine, for the shell's clipboard panel: name, size, folder, link.
                remoteFiles: () => remoteFiles ? (remoteFiles.files || []).map((file, index) => ({
                    name: file.name,
                    size: file.size,
                    folder: !!file.folder,
                    url: file.folder ? '' : `${base}/screen-clip?` + new URLSearchParams({ session, token: remoteFiles.token, index: String(index) }),
                })) : [],
                // A picture as a picture (pasted into a document, not as a file): RDP takes it as a bitmap.
                canPasteImage: () => clipImage !== 'none',
                pasteImage: file => {
                    if (!file || clipImage === 'none') {
                        return false;
                    }
                    if (clipImage === 'dib') {
                        toDib(file).then(dib => uploadFiles([dib], 'image')).catch(() => setStatus(text.clipFailed, true));
                    }
                    else {
                        uploadFiles([file], 'image');
                    }
                    return true;
                },
                pasteFiles: files => {
                    if (!clipFiles || !files || !files.length) {
                        return false;
                    }
                    if (!socket || socket.readyState !== WebSocket.OPEN) {
                        waitingFiles = Array.from(files);
                        // In the notice over the picture: the status line tells of the connection meanwhile.
                        showNotice(text.filesWaiting);
                        return true;
                    }
                    uploadFiles(Array.from(files), 'files');
                    return true;
                },
                sas: () => send('screen.sas', {}),
                toggleWindows,
                showWindow,
                setPointerMode: mode => {
                    pointerMode = mode === 'touchpad' ? 'touchpad' : 'direct';
                },
                focus: () => {
                    if (!coarse) {
                        sink.focus({ preventScroll: true });
                    }
                },
            };
            notifyShell();

            connect();
        })();
        </script>
        __TOUCHGUARD__
        </body>
        </html>
        """;
}
