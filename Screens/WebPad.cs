using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Lounge.Screens;

/// <summary>Drives a web page from the controller without asking anything of the page.
/// Input goes in through the DevTools protocol as trusted key, mouse and text events, so
/// it works on every site: TV-style sites (YouTube TV) get arrow keys and Enter, every
/// other site gets a pointer drawn inside the page (a native web view covers anything
/// Lounge paints, so the pointer and the hints live in the page itself).</summary>
public sealed class WebPad
{
    private readonly CoreWebView2 _web;
    private double _x = -1, _y = -1;
    private double _vw = 1280, _vh = 720;
    private bool _moveInFlight, _moveDirty;
    private string? _stickDir;
    private long _stickNext;
    private long _stickAt = -10_000;
    private bool _navBusy;

    /// <summary>The D-pad ring is on something (the pointer sits on its centre).</summary>
    public bool NavActive { get; private set; }

    public bool PointerMode { get; private set; }

    /// <summary>The page size the pointer is kept inside, in CSS pixels.</summary>
    public string Measured => FormattableString.Invariant($"{_vw}x{_vh}");

    public WebPad(CoreWebView2 web, bool pointer)
    {
        _web = web;
        PointerMode = pointer;
    }

    /// <summary>Runs in every page before its own scripts: the pointer, the hint bubble
    /// and a report to Lounge whenever a text field takes focus.</summary>
    public const string PageScript = """
        (() => {
          // WebView2 always defines window.chrome.webview, which marks the page as being
          // inside an app; Prime Video probes it and disables Play. Remove it before any
          // site script runs (Lounge doesn't use it: see WebScreen.Drain).
          try {
            if (window.chrome && 'webview' in window.chrome) {
              const d = Object.getOwnPropertyDescriptor(window.chrome, 'webview');
              if (!d || d.configurable) delete window.chrome.webview;
              else Object.defineProperty(window.chrome, 'webview', { get: () => undefined });
            }
          } catch (e) {}
          if (window.__lounge) return;
          const L = {};
          // Hidden from enumeration; messages for Lounge wait in a queue it reads (no app bridge in the page).
          Object.defineProperty(window, '__lounge', { value: L, enumerable: false });
          const post = o => {
            let q = window.__loungeQ;
            if (!q) { q = []; Object.defineProperty(window, '__loungeQ', { value: q, enumerable: false }); }
            if (q.length < 500) q.push(JSON.stringify(o));
          };
          let ptr, hint, timer, show = false;
          // An open modal dialog (or popover) is drawn above everything else on the page, so the
          // pointer and hints go inside it while it is open (Apple TV's sign-in is one).
          const topLayer = () => { try { return document.querySelector('dialog:modal, :popover-open'); } catch (e) { return null; } };
          const ensure = () => {
            const host = topLayer() || document.body || document.documentElement;
            if (!host) return false;
            if (!ptr) {
              ptr = document.createElement('div');
              ptr.style.cssText = 'position:fixed;left:-100px;top:-100px;width:26px;height:26px;margin:-13px 0 0 -13px;border-radius:50%;' +
                'background:rgba(255,255,255,.92);box-shadow:0 0 0 3px rgba(0,0,0,.35),0 6px 18px rgba(0,0,0,.45);' +
                'z-index:2147483647;pointer-events:none;display:none;transition:transform .08s';
              hint = document.createElement('div');
              hint.style.cssText = 'position:fixed;left:50%;bottom:44px;transform:translateX(-50%);padding:14px 28px;border-radius:20px;' +
                'background:rgba(18,18,22,.88);color:#fff;font:600 20px "Segoe UI Variable","Segoe UI",system-ui,sans-serif;' +
                'z-index:2147483647;pointer-events:none;opacity:0;transition:opacity .35s;white-space:pre-wrap;text-align:center;line-height:1.5;width:max-content;max-width:min(1100px,90vw);box-shadow:0 10px 40px rgba(0,0,0,.5)';
            }
            if (ptr.parentNode !== host) { host.appendChild(ptr); host.appendChild(hint); }
            return true;
          };
          L.mode = (pointer, x, y) => { show = pointer; if (!ensure()) return; ptr.style.display = pointer && !ringOn ? 'block' : 'none'; if (!pointer) navHide(); ptr.style.left = x + 'px'; ptr.style.top = y + 'px'; };
          // Lounge says where the pointer is as it moves it: over a frame from another site the
          // page itself hears no mouse movement, and the pointer would stop.
          L.at = (x, y) => { if (show && ensure()) { ptr.style.left = x + 'px'; ptr.style.top = y + 'px'; } };
          L.press = down => { if (ensure()) ptr.style.transform = down ? 'scale(.72)' : ''; };
          L.hint = (text, ms) => { if (!ensure()) return; hint.textContent = text; hint.style.opacity = 1; clearTimeout(timer); timer = setTimeout(() => hint.style.opacity = 0, ms || 5000); };
          L.size = () => innerWidth + ',' + innerHeight;
          // Lounge's volume display, drawn in the page (a web view covers what Lounge paints).
          // Built element by element: pages that enforce Trusted Types (YouTube) reject
          // innerHTML strings, which left YouTube with no volume display at all.
          let vol, volIcon, volFill, volText, volTimer;
          const el = (tag, css) => { const e = document.createElement(tag); e.style.cssText = css; return e; };
          L.volume = (pct, muted) => {
            const host = document.body || document.documentElement;
            if (!host) return;
            if (!vol) {
              vol = el('div', 'position:fixed;top:48px;right:56px;display:flex;align-items:center;gap:16px;padding:16px 24px;border-radius:22px;' +
                'background:rgba(18,18,22,.88);color:#fff;font:600 22px "Segoe UI Variable","Segoe UI",system-ui,sans-serif;z-index:2147483647;' +
                'pointer-events:none;opacity:0;transition:opacity .25s;box-shadow:0 10px 40px rgba(0,0,0,.5)');
              volIcon = el('span', '');
              const track = el('div', 'width:220px;height:8px;border-radius:4px;background:rgba(255,255,255,.22);overflow:hidden');
              volFill = el('div', 'height:100%;border-radius:4px;background:#fff;transition:width .12s');
              track.appendChild(volFill);
              volText = el('span', 'min-width:52px;text-align:right');
              vol.append(volIcon, track, volText);
            }
            if (vol.parentNode !== host) host.appendChild(vol);
            volIcon.textContent = muted || pct === 0 ? '🔇' : pct < 50 ? '🔉' : '🔊';
            volFill.style.width = (muted ? 0 : pct) + '%';
            volText.textContent = muted ? 'Muted' : pct + '%';
            vol.style.opacity = 1;
            clearTimeout(volTimer);
            volTimer = setTimeout(() => vol.style.opacity = 0, 1600);
          };
          // The element that really has focus: sign-in forms (Apple's among them) put their
          // fields inside web components, where document.activeElement is only the component.
          const deep = () => {
            let a = document.activeElement;
            while (a && a.shadowRoot && a.shadowRoot.activeElement) a = a.shadowRoot.activeElement;
            return a;
          };
          // Only a field a person can see: Apple's sign-in keeps a hidden copy of its email field
          // in a zero-height frame and moves focus there for a moment after each click.
          const visible = el => {
            const b = el.getBoundingClientRect();
            return innerWidth > 0 && innerHeight > 0 && b.width > 0 && b.height > 0 && b.bottom > 0 && b.top < innerHeight;
          };
          // Fields the keyboard was opened for, so the typing goes back to the same one.
          const fields = new Map();
          let fieldSeq = 0;
          const remember = el => {
            const id = 'f' + (++fieldSeq) + Math.random().toString(36).slice(2, 8);
            fields.set(id, el);
            if (fields.size > 8) fields.delete(fields.keys().next().value);
            return id;
          };
          L.refocus = id => { const el = fields.get(id); if (!el || !el.isConnected) return false; el.focus(); return true; };
          // What kind of field has focus, for the controller keyboard (never a password's contents).
          L.focused = () => {
            if (window !== window.top && !document.hasFocus()) return '';   // a frame answers only when it has the focus
            const el = deep();
            if (!el || !(el.isContentEditable || el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') || !visible(el)) return '';
            const password = el.type === 'password';
            return JSON.stringify({ label: el.getAttribute('aria-label') || el.placeholder || el.name || '', value: password ? '' : (el.value || ''), password, id: remember(el), max: el.maxLength > 0 ? el.maxLength : 0 });
          };
          // Selects the focused field's text so typing replaces it. Only in the frame that has
          // focus, and only a field: never the whole page.
          L.selectFocused = () => {
            if (window !== window.top && !document.hasFocus()) return;
            const el = deep();
            if (el && el.select) el.select();
            else if (el && el.isContentEditable) document.execCommand('selectAll');
          };
          // ---- D-pad navigation: a ring moves between the things a mouse could click, and
          // the pointer follows it (so hover menus open). Sites that aren't built for a remote
          // get the same control a TV app has.
          const SEL = 'a[href],button,input:not([type=hidden]),select,textarea,summary,[role=button],[role=link],[role=tab],[role=menuitem],' +
            '[role=option],[role=checkbox],[role=switch],[role=radio],[role=slider],[tabindex]:not([tabindex="-1"]),[onclick]';
          let ring, cur = null, ringOn = false, looping = false;
          const ringEl = () => {
            if (!ring) {
              ring = document.createElement('div');
              ring.style.cssText = 'position:fixed;left:0;top:0;width:0;height:0;border-radius:12px;box-sizing:border-box;border:4px solid #fff;' +
                'box-shadow:0 0 0 3px rgba(0,0,0,.55),0 0 26px rgba(255,255,255,.45);z-index:2147483647;pointer-events:none;display:none;' +
                'transition:left .12s,top .12s,width .12s,height .12s';
            }
            const host = document.body || document.documentElement;
            if (host && ring.parentNode !== host) host.appendChild(ring);
            return ring;
          };
          const navHide = () => { ringOn = false; cur = null; if (ring) ring.style.display = 'none'; if (ptr && show) ptr.style.display = 'block'; };
          const track = () => {
            if (!cur || !cur.isConnected) { navHide(); return; }
            const r = cur.getBoundingClientRect(), g = ringEl();
            g.style.left = (r.left - 6) + 'px'; g.style.top = (r.top - 6) + 'px';
            g.style.width = (r.width + 12) + 'px'; g.style.height = (r.height + 12) + 'px';
          };
          const loop = () => { if (!ringOn) { looping = false; return; } track(); requestAnimationFrame(loop); };
          const navShow = () => {
            ringOn = true;
            ringEl().style.display = 'block';
            if (ptr) ptr.style.display = 'none';
            track();
            if (!looping) { looping = true; requestAnimationFrame(loop); }
          };
          const onScreen = r => r.bottom > 0 && r.right > 0 && r.top < innerHeight && r.left < innerWidth;
          const usable = el => {
            const r = el.getBoundingClientRect();
            if (r.width < 6 || r.height < 6 || r.right + scrollX < 0 || r.bottom + scrollY < 0) return null;
            if (el.disabled || el === ring || el === ptr || el === hint || el.closest('[inert]')) return null;
            const s = getComputedStyle(el);
            if (s.visibility === 'hidden' || parseFloat(s.opacity) < 0.05) return null;
            if (onScreen(r)) {
              // Something else on top (a dialog over the page): not reachable.
              const hit = document.elementFromPoint(Math.min(Math.max(r.left + r.width / 2, 1), innerWidth - 2), Math.min(Math.max(r.top + r.height / 2, 1), innerHeight - 2));
              if (hit && !el.contains(hit) && !hit.contains(el)) return null;
            }
            return r;
          };
          const candidates = () => {
            const out = [];
            for (const el of document.querySelectorAll(SEL)) {
              const r = usable(el);
              if (!r) continue;
              // A button inside a link the same size is one thing to land on, not two.
              const up = el.parentElement && el.parentElement.closest(SEL);
              if (up) {
                const u = up.getBoundingClientRect();
                if (Math.abs(u.left - r.left) < 10 && Math.abs(u.top - r.top) < 10 && Math.abs(u.width - r.width) < 20 && Math.abs(u.height - r.height) < 20) continue;
              }
              out.push({ el, r });
            }
            return out;
          };
          const pick = (dir, from, list) => {
            const cx = r => r.left + (r.right - r.left) / 2, cy = r => r.top + (r.bottom - r.top) / 2;
            let best = null, bestScore = Infinity;
            for (const c of list) {
              const r = c.r;
              let primary, overlap, off;
              if (dir === 'right' || dir === 'left') {
                if (dir === 'right' ? (cx(r) <= cx(from) + 2 || r.left < from.left + 4) : (cx(r) >= cx(from) - 2 || r.right > from.right - 4)) continue;
                primary = Math.max(0, dir === 'right' ? r.left - from.right : from.left - r.right);
                overlap = Math.min(r.bottom, from.bottom) - Math.max(r.top, from.top);
                off = Math.abs(cy(r) - cy(from));
                // Sideways stays near the row: never a leap to a menu at the other end of the page.
                const gap = Math.max(r.top - from.bottom, from.top - r.bottom);
                if (overlap <= 0 && (gap > innerHeight * 0.25 || gap > Math.max(from.bottom - from.top, r.bottom - r.top))) continue;
              } else {
                if (dir === 'down' ? (cy(r) <= cy(from) + 2 || r.top < from.top + 4) : (cy(r) >= cy(from) - 2 || r.bottom > from.bottom - 4)) continue;
                primary = Math.max(0, dir === 'down' ? r.top - from.bottom : from.top - r.bottom);
                overlap = Math.min(r.right, from.right) - Math.max(r.left, from.left);
                off = Math.abs(cx(r) - cx(from));
              }
              const score = primary + (overlap > 0 ? 0 : off * 2) + off * 0.15;
              if (score < bestScore) { bestScore = score; best = c; }
            }
            return best;
          };
          const centre = el => {
            const r = el.getBoundingClientRect();
            return { x: Math.round(Math.min(Math.max(r.left + r.width / 2, 0), innerWidth - 1)), y: Math.round(Math.min(Math.max(r.top + r.height / 2, 0), innerHeight - 1)) };
          };
          const focusOn = el => {
            cur = el;
            const r = el.getBoundingClientRect();
            if (r.top < 0 || r.bottom > innerHeight) el.scrollIntoView({ block: r.height > innerHeight * 0.8 ? 'start' : 'center', inline: 'nearest', behavior: 'instant' });
            else if (r.left < 0 || r.right > innerWidth) el.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
            navShow();
            return Object.assign({ k: 'move' }, centre(el));
          };
          // The video that fills the page, if one does.
          const bigVideo = () => {
            for (const v of document.querySelectorAll('video')) {
              const r = v.getBoundingClientRect();
              if (v.readyState > 0 && r.width * r.height > innerWidth * innerHeight * (document.fullscreenElement ? 0.2 : 0.5)) return v;
            }
            return null;
          };
          const playerState = () => document.fullscreenElement ? 'fs' : bigVideo() ? 'player' : '';
          // Play or pause the video itself, for players that ignore the Space key.
          L.toggle = paused => { const v = bigVideo(); if (!v || v.paused !== paused) return 'ok'; if (v.paused) v.play().catch(() => {}); else v.pause(); return 'toggled'; };
          L.paused = () => { const v = bigVideo(); return v ? String(v.paused) : ''; };
          L.player = playerState;
          L.navHide = navHide;
          L.navCentre = () => cur && cur.isConnected && ringOn ? JSON.stringify(centre(cur)) : '';
          // One D-pad press. In a video, left and right are the player's own seek keys until
          // the ring is on its controls (up or down brings it there).
          L.dpad = (dir, px, py) => {
            const player = playerState() !== '';
            const active = ringOn && cur && cur.isConnected;
            if (player && !active && (dir === 'left' || dir === 'right')) return JSON.stringify({ k: 'key' });
            const list = candidates();
            const others = list.filter(c => !cur || (c.el !== cur && !c.el.contains(cur) && !cur.contains(c.el)));
            let from = active ? cur.getBoundingClientRect() : null;
            if (!from) {
              if (!player) {
                // The first press lands on whatever is nearest the pointer.
                let best = null, d = Infinity;
                for (const c of list) {
                  if (!onScreen(c.r)) continue;
                  const dx = c.r.left + c.r.width / 2 - px, dy = c.r.top + c.r.height / 2 - py, e = dx * dx + dy * dy;
                  if (e < d) { d = e; best = c; }
                }
                return JSON.stringify(best ? focusOn(best.el) : { k: 'key' });
              }
              // Up or down in a video: onto the player's own controls, the ones over the picture.
              const v = bigVideo(), vr = v ? v.getBoundingClientRect() : { left: 0, top: 0, right: innerWidth, bottom: innerHeight };
              const over = others.filter(c => c.r.left >= vr.left - 10 && c.r.right <= vr.right + 10 && c.r.top >= vr.top - 10 && c.r.bottom <= vr.bottom + 10);
              const mx = (vr.left + vr.right) / 2, my = (vr.top + vr.bottom) / 2;
              const first = pick(dir, { left: mx, right: mx, top: my, bottom: my }, over);
              return JSON.stringify(first ? focusOn(first.el) : { k: 'key' });
            }
            const prev = cur;
            let next = pick(dir, from, others);
            if (next) {
              const res = focusOn(next.el);
              if (onScreen(next.el.getBoundingClientRect())) return JSON.stringify(res);
              // A carousel that slides by transform doesn't scroll: the nearest one on screen instead.
              next = pick(dir, from, others.filter(c => onScreen(c.r)));
              if (next) return JSON.stringify(focusOn(next.el));
              if (active) focusOn(prev); else navHide();
            }
            if (dir === 'up' || dir === 'down') {
              scrollBy({ top: (dir === 'down' ? 1 : -1) * innerHeight * 0.4, behavior: 'instant' });
              if (cur && ringOn && onScreen(cur.getBoundingClientRect())) return JSON.stringify(Object.assign({ k: 'scroll' }, centre(cur)));
              navHide();
              return JSON.stringify({ k: 'scroll' });
            }
            return JSON.stringify(active ? Object.assign({ k: 'stay' }, centre(cur)) : { k: 'key' });
          };
          // The page's size, whenever it changes (the window can still be restoring when a
          // page finishes loading, and zoom changes it too).
          if (window === window.top) addEventListener('resize', () => post({ kind: 'size', w: innerWidth, h: innerHeight }));
          addEventListener('mousemove', e => { if (show && ensure()) { ptr.style.left = e.clientX + 'px'; ptr.style.top = e.clientY + 'px'; } }, true);
          const editable = el => el && (el.isContentEditable || el.tagName === 'TEXTAREA' ||
            (el.tagName === 'INPUT' && !/^(button|submit|checkbox|radio|range|color|file|image|reset|hidden)$/i.test(el.type)));
          const report = el => {
            if (!visible(el)) return;
            const label = el.getAttribute('aria-label') || el.placeholder || el.name || '';
            const search = el.type === 'search' || /search|query|^q$/i.test((el.name || '') + ' ' + (el.id || '') + ' ' + label) || !!el.closest('form[role=search]');
            // A password field's contents never leave the page.
            const password = el.type === 'password';
            post({ kind: 'text', label, value: password ? '' : (el.value || ''), search, password, id: remember(el), max: el.maxLength > 0 ? el.maxLength : 0 });
          };
          // Passkeys ("Sign in with iPhone"): Windows shows its own window for them, which a
          // full-screen Lounge kept on top would hide. Tell Lounge while one is open.
          try {
            const cc = navigator.credentials;
            if (cc && !cc.__loungeWrapped) {
              Object.defineProperty(cc, '__loungeWrapped', { value: true, enumerable: false });
              for (const m of ['get', 'create']) {
                const f = cc[m] && cc[m].bind(cc);
                if (!f) continue;
                cc[m] = function (o) {
                  // Autofill suggestions (conditional mediation) open no window.
                  if (!o || !o.publicKey || o.mediation === 'conditional') return f(o);
                  post({ kind: 'passkey', on: true });
                  // Self-checks: a stand-in that fails after a moment, so no Windows window opens.
                  const p = window.__loungeNoPasskey
                    ? new Promise((_, no) => setTimeout(() => no(new DOMException('self-check', 'NotAllowedError')), 1500))
                    : f(o);
                  p.then(() => post({ kind: 'passkey', on: false }), err => post({ kind: 'passkey', on: false, error: err ? String(err.name || '') + ': ' + String(err.message || err).slice(0, 200) : '' }));
                  return p;
                };
              }
            }
          } catch (e) {}
          // Letters typed on a real keyboard (Lounge itself only sends arrows, Enter and the like).
          document.addEventListener('keydown', e => {
            if (e.isTrusted && e.key && e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) post({ kind: 'physical' });
          }, true);
          document.addEventListener('focusin', e => {
            // Inside a web component the event names the component; the path starts at the field.
            const el = (e.composedPath && e.composedPath()[0]) || e.target;
            if (editable(el)) report(el);
          }, true);
          // A click on a field that already has focus (a sign-in form focuses its first field
          // when it opens, Apple's does) brings up the keyboard too: no focus change happens.
          document.addEventListener('click', e => {
            const el = (e.composedPath && e.composedPath()[0]) || e.target;
            if (editable(el) && el === deep()) report(el);
          }, true);
        })();
        """;

    public async Task Install()
    {
        await _web.AddScriptToExecuteOnDocumentCreatedAsync(PageScript);
    }

    /// <summary>Called after every navigation: re-measure the page and show the pointer.</summary>
    public async Task PageReady()
    {
        try
        {
            await _web.ExecuteScriptAsync(PageScript);
            var size = JsonSerializer.Deserialize<string>(await _web.ExecuteScriptAsync("window.__lounge.size()")) ?? "";
            var parts = size.Split(',');
            if (parts.Length == 2 && double.TryParse(parts[0], out var w) && double.TryParse(parts[1], out var h) && w > 0 && h > 0)
            {
                _vw = w;
                _vh = h;
            }
            NavActive = false;
            if (_x < 0) { _x = _vw / 2; _y = _vh / 2; }
            _x = Math.Clamp(_x, 0, _vw - 1);
            _y = Math.Clamp(_y, 0, _vh - 1);
            await ShowMode();
        }
        catch (Exception) { }
    }

    public string HelpText => PointerMode
        ? "D-pad: move  ·  A: select  ·  Left stick: pointer  ·  Right stick: scroll  ·  LT/RT: back/forward  ·  Y: keyboard  ·  X: arrow keys  ·  B: back  ·  View: options  ·  Hold B: leave\n" +
          "In a video: A play/pause  ·  ◀ ▶ or LT/RT seek  ·  ▲ ▼ player controls  ·  B leaves full screen"
        : "D-pad: move  ·  A: select  ·  B: back  ·  Y: keyboard  ·  X: pointer  ·  View: options  ·  Hold B: leave";

    public async Task Volume(int percent, bool muted)
    {
        try { await _web.ExecuteScriptAsync($"window.__lounge && window.__lounge.volume({Math.Clamp(percent, 0, 100)}, {(muted ? "true" : "false")})"); }
        catch (Exception) { }
    }

    public async Task Hint(string text, int ms = 5000)
    {
        try { await _web.ExecuteScriptAsync($"window.__lounge && window.__lounge.hint({JsonSerializer.Serialize(text)}, {ms})"); }
        catch (Exception) { }
    }

    public async Task TogglePointer()
    {
        PointerMode = !PointerMode;
        await ShowMode();
        await Hint(HelpText, 6000);
    }

    private async Task ShowMode()
    {
        try { await _web.ExecuteScriptAsync($"window.__lounge && window.__lounge.mode({(PointerMode ? "true" : "false")}, {_x:0}, {_y:0})"); }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ keys

    private static readonly Dictionary<string, (string Code, int Vk, string? Text)> Keys = new()
    {
        ["ArrowUp"] = ("ArrowUp", 38, null), ["ArrowDown"] = ("ArrowDown", 40, null),
        ["ArrowLeft"] = ("ArrowLeft", 37, null), ["ArrowRight"] = ("ArrowRight", 39, null),
        ["Enter"] = ("Enter", 13, "\r"), [" "] = ("Space", 32, " "), ["Escape"] = ("Escape", 27, null), ["Backspace"] = ("Backspace", 8, null),
    };

    /// <summary>How long a key or click is held. YouTube TV ignores Enter on some buttons
    /// ("Watch as guest") when down and up arrive in the same frame, as a real remote never does.</summary>
    public const int PressMs = 70;

    /// <summary>A key press with the key held for <paramref name="holdMs"/>, like a real button.</summary>
    public async Task Key(string key, int holdMs = PressMs)
    {
        var (code, vk, text) = Keys[key];
        object down = text is null
            ? new { type = "rawKeyDown", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk }
            : new { type = "keyDown", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, text, unmodifiedText = text };
        await Send("Input.dispatchKeyEvent", down);
        if (holdMs > 0) await Task.Delay(holdMs);
        await Send("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk });
    }

    public Task InsertText(string text) => Send("Input.insertText", new { text });

    // ------------------------------------------------------------------ pointer

    /// <summary>The page changed size (the window finished restoring, or the zoom changed).</summary>
    public void Resized(double w, double h)
    {
        if (w <= 0 || h <= 0) return;
        if (_vw > 0 && _vh > 0) { _x = _x / _vw * w; _y = _y / _vh * h; }
        _vw = w;
        _vh = h;
        _x = Math.Clamp(_x, 0, _vw - 1);
        _y = Math.Clamp(_y, 0, _vh - 1);
    }

    public void MovePointer(double dx, double dy)
    {
        _stickAt = Environment.TickCount64;
        if (NavActive)
        {
            NavActive = false;
            _ = _web.ExecuteScriptAsync("window.__lounge && window.__lounge.navHide && window.__lounge.navHide()");
        }
        _x = Math.Clamp(_x + dx, 0, _vw - 1);
        _y = Math.Clamp(_y + dy, 0, _vh - 1);
        if (_moveInFlight) { _moveDirty = true; return; }
        _ = SendMove();
    }

    private async Task SendMove()
    {
        _moveInFlight = true;
        do
        {
            _moveDirty = false;
            await Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = _x, y = _y });
            try { await _web.ExecuteScriptAsync(FormattableString.Invariant($"window.__lounge && window.__lounge.at && window.__lounge.at({_x:0.#}, {_y:0.#})")); }
            catch (Exception) { }
        } while (_moveDirty);
        _moveInFlight = false;
    }

    /// <summary>Whether a video fills the page: "fs" (full screen), "player", or "".</summary>
    public async Task<string> Player()
    {
        try { return JsonSerializer.Deserialize<string>(await _web.ExecuteScriptAsync("window.__lounge && window.__lounge.player ? window.__lounge.player() : ''")) ?? ""; }
        catch (Exception) { return ""; }
    }

    /// <summary>A D-pad press on a site that isn't built for a remote: the ring moves to the
    /// nearest thing in that direction and the pointer follows (hover menus open). In a
    /// video, left and right seek until the ring is on the player's controls.</summary>
    public async Task DPad(string dir)
    {
        if (_navBusy) return;
        _navBusy = true;
        try
        {
            if (!NavActive)
            {
                // A small mouse move first: players show their controls, menus wake up.
                await Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = Math.Max(0, _x - 1), y = _y });
                await Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = _x, y = _y });
                // Players fade their controls in.
                await Task.Delay(dir is "up" or "down" && await Player() != "" ? 400 : 120);
            }
            var raw = await _web.ExecuteScriptAsync(FormattableString.Invariant($"window.__lounge && window.__lounge.dpad ? window.__lounge.dpad('{dir}', {_x:0.#}, {_y:0.#}) : ''"));
            var json = JsonSerializer.Deserialize<string>(raw);
            if (string.IsNullOrEmpty(json)) { await Key(ArrowFor(dir)); return; }
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var kind = r.GetProperty("k").GetString();
            if (kind == "key") { NavActive = false; await Key(ArrowFor(dir)); return; }
            if (r.TryGetProperty("x", out var x) && r.TryGetProperty("y", out var y))
            {
                _x = Math.Clamp(x.GetDouble(), 0, _vw - 1);
                _y = Math.Clamp(y.GetDouble(), 0, _vh - 1);
                NavActive = true;
                if (kind == "move") await Send("Input.dispatchMouseEvent", new { type = "mouseMoved", x = _x, y = _y });
            }
            else NavActive = false;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or System.Runtime.InteropServices.COMException) { }
        finally { _navBusy = false; }
    }

    private async Task<string> Eval(string script)
    {
        try { return JsonSerializer.Deserialize<string>(await _web.ExecuteScriptAsync(script)) ?? ""; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return ""; }
    }

    private static string ArrowFor(string dir) => dir switch { "up" => "ArrowUp", "down" => "ArrowDown", "left" => "ArrowLeft", _ => "ArrowRight" };

    /// <summary>A: what the ring is on; in a video with no ring, play or pause (unless the
    /// stick just aimed the pointer at something); otherwise a click at the pointer.</summary>
    public async Task Accept()
    {
        if (NavActive)
        {
            try
            {
                var json = JsonSerializer.Deserialize<string>(await _web.ExecuteScriptAsync("window.__lounge && window.__lounge.navCentre ? window.__lounge.navCentre() : ''"));
                if (!string.IsNullOrEmpty(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    _x = Math.Clamp(doc.RootElement.GetProperty("x").GetDouble(), 0, _vw - 1);
                    _y = Math.Clamp(doc.RootElement.GetProperty("y").GetDouble(), 0, _vh - 1);
                }
                else NavActive = false;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        else if (Environment.TickCount64 - _stickAt > 2500 && await Player() != "")
        {
            // Space, the player's own key; if the video didn't change, play or pause it directly.
            var before = await Eval("window.__lounge && window.__lounge.paused ? window.__lounge.paused() : ''");
            await Key(" ");
            await Task.Delay(250);
            if (before is "true" or "false") await Eval($"window.__lounge.toggle({before})");
            return;
        }
        await Click();
    }

    /// <summary>B in a video: off the player's controls first, then out of full screen.
    /// False when B should do what it does on any page.</summary>
    public async Task<bool> BackInPlayer()
    {
        var player = await Player();
        if (player == "") return false;
        if (NavActive)
        {
            NavActive = false;
            try { await _web.ExecuteScriptAsync("window.__lounge && window.__lounge.navHide && window.__lounge.navHide()"); } catch (Exception) { }
            return true;
        }
        if (player != "fs") return false;
        try { await _web.ExecuteScriptAsync("document.exitFullscreen && document.exitFullscreen()"); } catch (Exception) { }
        return true;
    }

    public async Task Click()
    {
        _ = _web.ExecuteScriptAsync("window.__lounge && window.__lounge.press(true)");
        await Send("Input.dispatchMouseEvent", new { type = "mousePressed", x = _x, y = _y, button = "left", buttons = 1, clickCount = 1 });
        await Task.Delay(PressMs);
        await Send("Input.dispatchMouseEvent", new { type = "mouseReleased", x = _x, y = _y, button = "left", buttons = 0, clickCount = 1 });
        _ = _web.ExecuteScriptAsync("window.__lounge && window.__lounge.press(false)");
    }

    public Task Scroll(double dx, double dy) =>
        Send("Input.dispatchMouseEvent", new { type = "mouseWheel", x = PointerMode ? _x : _vw / 2, y = PointerMode ? _y : _vh / 2, deltaX = dx, deltaY = dy });

    /// <summary>In key mode the left stick works like the D-pad: one step when pushed,
    /// then repeating while held.</summary>
    public string? StickToKey(float x, float y, float value, long now)
    {
        if (value < 0.5f) { _stickDir = null; return null; }
        var dir = Math.Abs(x) > Math.Abs(y) ? (x > 0 ? "ArrowRight" : "ArrowLeft") : (y > 0 ? "ArrowUp" : "ArrowDown");
        if (dir != _stickDir) { _stickDir = dir; _stickNext = now + 380; return dir; }
        if (now < _stickNext) return null;
        _stickNext = now + 140;
        return dir;
    }

    public void StickReleased() => _stickDir = null;

    private async Task Send(string method, object args)
    {
        try { await _web.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args)); }
        catch (Exception) { }
    }
}
