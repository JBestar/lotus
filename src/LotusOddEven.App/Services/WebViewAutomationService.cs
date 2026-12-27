using System.Text.Json;
using Microsoft.Web.WebView2.Wpf;

namespace LotusOddEven.App.Services;

/// <summary>
/// WebView2 DOM helpers: navigate, click (incl. off-screen), crop/restore game view.
/// </summary>
public sealed class WebViewAutomationService
{
    private WebView2? _webView;

    public void Attach(WebView2 webView) => _webView = webView;

    /// <summary>Raised once after CoreWebView2 is ready (DocumentCreated inject hooks here).</summary>
    public event Func<Task>? CoreReady;

    private bool _coreReadyRaised;

    public async Task EnsureCoreAsync()
    {
        if (_webView is null)
            throw new InvalidOperationException("WebView2가 연결되지 않았습니다.");
        await _webView.EnsureCoreWebView2Async();
        if (!_coreReadyRaised)
        {
            _coreReadyRaised = true;
            var handlers = CoreReady;
            if (handlers is not null)
            {
                foreach (var d in handlers.GetInvocationList())
                {
                    if (d is Func<Task> fn)
                        await fn();
                }
            }
        }
    }

    public static string NormalizeUrl(string domainOrUrl)
    {
        var raw = (domainOrUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("도메인이 비어 있습니다.");
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw;
        return raw;
    }

    public async Task NavigateAsync(string domainOrUrl)
    {
        await EnsureCoreAsync();
        var url = NormalizeUrl(domainOrUrl);
        _webView!.CoreWebView2.Navigate(url);
    }

    public async Task WaitForDocumentReadyAsync(CancellationToken ct, int timeoutMs = 20000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var state = await EvalRawAsync("document.readyState");
            if (state.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
                state.Contains("interactive", StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(200, ct);
        }
    }

    public async Task<bool> ExistsAsync(string cssSelector)
    {
        var sel = EscapeJs(cssSelector);
        return await EvalBoolAsync($$"""
            (() => !!document.querySelector('{{sel}}'))()
            """);
    }

    public async Task<bool> ContainsTextAsync(string text, string? cssRoot = null)
    {
        var t = EscapeJs(text);
        var root = string.IsNullOrWhiteSpace(cssRoot)
            ? "document.body"
            : $"document.querySelector('{EscapeJs(cssRoot)}')";
        return await EvalBoolAsync($$"""
            (() => {
              const root = {{root}};
              if (!root) return false;
              return (root.innerText || root.textContent || '').includes('{{t}}');
            })()
            """);
    }

    public async Task<bool> WaitForAsync(string cssSelector, CancellationToken ct, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (await ExistsAsync(cssSelector))
                return true;
            await Task.Delay(250, ct);
        }
        return false;
    }

    public async Task<bool> WaitForTextAsync(string text, CancellationToken ct, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (await ContainsTextAsync(text))
                return true;
            await Task.Delay(250, ct);
        }
        return false;
    }

    /// <summary>
    /// Sets input value and dispatches input/change/keyup for React/Vue forms.
    /// </summary>
    public async Task<bool> SetInputValueAsync(string cssSelector, string value)
    {
        var sel = EscapeJs(cssSelector);
        var val = EscapeJs(value);
        return await EvalBoolAsync($$"""
            (() => {
              const el = document.querySelector('{{sel}}');
              if (!el) return false;
              el.focus();
              const proto = el.tagName === 'TEXTAREA'
                ? window.HTMLTextAreaElement.prototype
                : window.HTMLInputElement.prototype;
              const desc = Object.getOwnPropertyDescriptor(proto, 'value');
              if (desc && desc.set) desc.set.call(el, '{{val}}');
              else el.value = '{{val}}';
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              el.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true }));
              return true;
            })()
            """);
    }

    /// <summary>
    /// Dispatches mousedown → mouseup → click (bypasses some .click() guards).
    /// </summary>
    public async Task<bool> ClickElementAsync(string cssSelector)
    {
        var sel = EscapeJs(cssSelector);
        return await EvalBoolAsync($$"""
            (() => {
              const el = document.querySelector('{{sel}}');
              if (!el) return false;
              el.scrollIntoView({ block: 'center', inline: 'center' });
              const opts = { bubbles: true, cancelable: true, view: window };
              el.dispatchEvent(new MouseEvent('mousedown', opts));
              el.dispatchEvent(new MouseEvent('mouseup', opts));
              el.dispatchEvent(new MouseEvent('click', opts));
              return true;
            })()
            """);
    }

    /// <summary>
    /// Clicks an element even if off-screen or covered. Searches main document and all reachable iframes.
    /// Never uses display:none; uses synthetic mouse events only.
    /// </summary>
    public async Task<bool> ClickElementInvisibleAsync(string cssSelector)
    {
        var sel = EscapeJs(cssSelector);
        return await EvalBoolAsync($$"""
            (() => {
              function collectDocs(rootDoc, out) {
                out.push(rootDoc);
                const frames = rootDoc.querySelectorAll('iframe');
                for (const f of frames) {
                  try {
                    const d = f.contentDocument;
                    if (d) collectDocs(d, out);
                  } catch (_) { /* cross-origin */ }
                }
              }
              function dispatchClick(el, win) {
                const opts = { bubbles: true, cancelable: true, view: win || window };
                el.dispatchEvent(new MouseEvent('mousedown', opts));
                el.dispatchEvent(new MouseEvent('mouseup', opts));
                el.dispatchEvent(new MouseEvent('click', opts));
              }
              const docs = [];
              collectDocs(document, docs);
              for (const doc of docs) {
                const el = doc.querySelector('{{sel}}');
                if (!el) continue;
                const win = doc.defaultView || window;
                dispatchClick(el, win);
                return true;
              }
              return false;
            })()
            """);
    }

    /// <summary>
    /// Finds element by tag whose visible text contains <paramref name="text"/> and clicks it.
    /// </summary>
    public async Task<bool> ClickByTextAsync(string tagName, string text)
    {
        var tag = EscapeJs(tagName);
        var t = EscapeJs(text);
        return await EvalBoolAsync($$"""
            (() => {
              const nodes = Array.from(document.querySelectorAll('{{tag}}'));
              const el = nodes.find(n => (n.innerText || n.textContent || '').replace(/\s+/g,' ').includes('{{t}}'));
              if (!el) return false;
              el.scrollIntoView({ block: 'center', inline: 'center' });
              const opts = { bubbles: true, cancelable: true, view: window };
              el.dispatchEvent(new MouseEvent('mousedown', opts));
              el.dispatchEvent(new MouseEvent('mouseup', opts));
              el.dispatchEvent(new MouseEvent('click', opts));
              return true;
            })()
            """);
    }

    /// <summary>Evaluates an IIFE in the page and returns its string result.</summary>
    public Task<string> EvalTextAsync(string iife) => EvalRawAsync(iife);

    /// <summary>Returns trimmed textContent of the first matching element (main doc + iframes).</summary>
    public async Task<string> GetTextAsync(string cssSelector)
    {
        var sel = EscapeJs(cssSelector);
        return await EvalRawAsync($$"""
            (() => {
              function collectDocs(rootDoc, out) {
                out.push(rootDoc);
                const frames = rootDoc.querySelectorAll('iframe');
                for (const f of frames) {
                  try {
                    const d = f.contentDocument;
                    if (d) collectDocs(d, out);
                  } catch (_) {}
                }
              }
              const docs = [];
              collectDocs(document, docs);
              for (const doc of docs) {
                const el = doc.querySelector('{{sel}}');
                if (el) return (el.textContent || '').trim();
              }
              return '';
            })()
            """);
    }

    /// <summary>True when the current document is the sho-001 / sho-005 Vue mini-game layout.</summary>
    public Task<bool> HasSho001LayoutAsync() =>
        EvalBoolAsync("""
            (() => !!document.querySelector('iframe.mini-game-frame__iframe, .mini-game-frame'))()
            """);

    /// <summary>
    /// Full-screen crop through nested frames:
    /// hide site chrome → move #game_iframe to body → fill mainFrame → .iframewrap → lotus iframe.
    /// Betting UI (#rightmenu2, .betting, #btnBett) is NOT display:none'd.
    /// </summary>
    public async Task<bool> CropGameViewAsync(
        string? gameIframeSelector = null,
        string? shellSelector = null,
        string? shellFallback = null)
    {
        await EnsureCoreAsync();
        var gameSel = EscapeJs(gameIframeSelector
            ?? "iframe[src*='lotus.livevd.com'], iframe[src*='/oe'], iframe[src*='play.lotusgm.net'], iframe[name='stream_frm']");
        var shellSel = EscapeJs(shellSelector ?? "#game_iframe");
        var shellFb = EscapeJs(shellFallback
            ?? "#mini_screen, .mini-game-frame-container, .scaled-iframe-wrapper");
        var mainSel = EscapeJs(
            "iframe[name='mainFrame'], #mini_screen > iframe, #mini_screen iframe, " +
            "iframe[name='stream_frm'], iframe[src*='play.lotusgm.net']");
        var wrapSel = EscapeJs(".iframewrap, .scaled-iframe-wrapper");
        var hideSel = EscapeJs(
            ".header-arr, #leftmenu, #rightmenu, .footer, .footer.only_pc, .hader_top_arr, .top-up-arrow, " +
            "header.header, .navbar, .navbar-bottom, .footer_wrap, .under-navbar, .v-navigation-drawer");

        return await EvalBoolAsync($$"""
            (() => {
              function mark(el) {
                if (!el || el.getAttribute('data-lotus-crop-node') === '1') return;
                el.setAttribute('data-lotus-prev-style', el.getAttribute('style') || '');
                el.setAttribute('data-lotus-crop-node', '1');
              }
              function fillFixed(el) {
                mark(el);
                el.style.setProperty('position', 'fixed', 'important');
                el.style.setProperty('top', '0', 'important');
                el.style.setProperty('left', '0', 'important');
                el.style.setProperty('right', '0', 'important');
                el.style.setProperty('bottom', '0', 'important');
                el.style.setProperty('width', '100vw', 'important');
                el.style.setProperty('height', '100vh', 'important');
                el.style.setProperty('z-index', '99999', 'important');
                el.style.setProperty('margin', '0', 'important');
                el.style.setProperty('max-width', 'none', 'important');
                el.style.setProperty('max-height', 'none', 'important');
                el.style.setProperty('overflow', 'hidden', 'important');
              }
              function fillParent(el) {
                mark(el);
                // Keep iframe/containers renderable — never display:none / 0x0
                el.style.setProperty('display', 'block', 'important');
                el.style.setProperty('visibility', 'visible', 'important');
                el.style.setProperty('opacity', '1', 'important');
                el.style.setProperty('position', 'absolute', 'important');
                el.style.setProperty('top', '0', 'important');
                el.style.setProperty('left', '0', 'important');
                el.style.setProperty('width', '100%', 'important');
                el.style.setProperty('height', '100%', 'important');
                el.style.setProperty('min-width', '1px', 'important');
                el.style.setProperty('min-height', '1px', 'important');
                el.style.setProperty('margin', '0', 'important');
                el.style.setProperty('max-width', 'none', 'important');
                el.style.setProperty('max-height', 'none', 'important');
                el.style.setProperty('transform', 'none', 'important');
                el.style.setProperty('-webkit-transform', 'none', 'important');
                el.style.setProperty('-moz-transform', 'none', 'important');
                el.style.setProperty('-ms-transform', 'none', 'important');
                el.style.setProperty('-o-transform', 'none', 'important');
                el.style.setProperty('pointer-events', 'auto', 'important');
              }
              function tryDoc(iframe) {
                try { return iframe.contentDocument || iframe.contentWindow?.document || null; }
                catch (_) { return null; }
              }
              function hideChrome() {
                document.querySelectorAll('{{hideSel}}').forEach(el => {
                  if (el.getAttribute('data-lotus-hide') === '1') return;
                  el.setAttribute('data-lotus-prev-style', el.getAttribute('style') || '');
                  el.setAttribute('data-lotus-hide', '1');
                  el.style.setProperty('display', 'none', 'important');
                });
              }

              // sho-005 only — mn102 uses CropMn102LetterboxAsync (never this fillParent path).
              if (document.documentElement.getAttribute('data-lotus-crop-active') === '1')
                return true;

              hideChrome();

              let shell = document.querySelector('{{shellSel}}');
              if (!shell) {
                for (const part of '{{shellFb}}'.split(',')) {
                  shell = document.querySelector(part.trim());
                  if (shell) break;
                }
              }
              if (!shell) {
                const g = document.querySelector('{{gameSel}}');
                shell = g ? g.parentElement : null;
              }
              if (!shell) return false;

              // Reparent to body so position:fixed is viewport-relative
              // (avoids transform/filter containing blocks on ancestors).
              if (shell.parentElement !== document.body) {
                const ph = document.createElement('div');
                ph.id = 'lotus-crop-placeholder';
                ph.setAttribute('data-lotus-placeholder', '1');
                ph.style.cssText = 'display:none!important;';
                shell.parentElement.insertBefore(ph, shell);
                shell.setAttribute('data-lotus-reparented', '1');
                document.body.appendChild(shell);
              }

              fillFixed(shell);
              shell.style.setProperty('background', '#000', 'important');

              const mini = shell.id === 'mini_screen' ? shell : shell.querySelector('#mini_screen');
              if (mini && mini !== shell) {
                fillParent(mini);
                mini.style.setProperty('position', 'relative', 'important');
                mini.style.setProperty('width', '100%', 'important');
                mini.style.setProperty('height', '100%', 'important');
              }

              let mainFrame = (mini || shell).querySelector('{{mainSel}}')
                || document.querySelector('{{mainSel}}');
              if (!mainFrame && shell)
                mainFrame = shell.querySelector('iframe');
              if (!mainFrame) {
                document.documentElement.setAttribute('data-lotus-crop-active', '1');
                return false;
              }

              fillParent(mainFrame);
              mainFrame.style.setProperty('position', 'absolute', 'important');
              mainFrame.style.setProperty('border', '0', 'important');

              const mainDoc = tryDoc(mainFrame);
              let gameOk = false;
              if (mainDoc) {
                if (mainDoc.documentElement) {
                  mark(mainDoc.documentElement);
                  mainDoc.documentElement.style.setProperty('width', '100%', 'important');
                  mainDoc.documentElement.style.setProperty('height', '100%', 'important');
                  mainDoc.documentElement.style.setProperty('overflow', 'hidden', 'important');
                }
                if (mainDoc.body) {
                  mark(mainDoc.body);
                  mainDoc.body.style.setProperty('width', '100%', 'important');
                  mainDoc.body.style.setProperty('height', '100%', 'important');
                  mainDoc.body.style.setProperty('margin', '0', 'important');
                  mainDoc.body.style.setProperty('overflow', 'hidden', 'important');
                  mainDoc.body.style.setProperty('position', 'relative', 'important');
                }

                const wrap = mainDoc.querySelector('{{wrapSel}}');
                if (wrap) {
                  fillParent(wrap);
                  wrap.style.setProperty('position', 'absolute', 'important');
                  wrap.style.setProperty('inset', '0', 'important');
                }

                let game = mainDoc.querySelector('{{gameSel}}');
                if (!game && wrap) game = wrap.querySelector('iframe');
                if (!game) game = mainDoc.querySelector('iframe');
                if (game) {
                  fillParent(game);
                  game.style.setProperty('position', 'absolute', 'important');
                  game.style.setProperty('inset', '0', 'important');
                  game.style.setProperty('border', '0', 'important');
                  game.style.setProperty('display', 'block', 'important');
                  game.style.setProperty('visibility', 'visible', 'important');
                  game.style.setProperty('opacity', '1', 'important');
                  game.style.setProperty('width', '100%', 'important');
                  game.style.setProperty('height', '100%', 'important');
                  game.style.setProperty('min-width', '320px', 'important');
                  game.style.setProperty('min-height', '240px', 'important');
                  const gr = game.getBoundingClientRect();
                  gameOk = gr.width > 0 && gr.height > 0;
                  if (!gameOk) {
                    // Force layout size if CSS collapsed the box
                    game.style.setProperty('width', '100vw', 'important');
                    game.style.setProperty('height', '100vh', 'important');
                    const gr2 = game.getBoundingClientRect();
                    gameOk = gr2.width > 0 && gr2.height > 0;
                  }
                }
                gameOk = gameOk || !!wrap;
              }

              // Shell/mainFrame must remain visible with positive size
              const shellRect = shell.getBoundingClientRect();
              if (shellRect.width < 1 || shellRect.height < 1) {
                fillFixed(shell);
                shell.style.setProperty('display', 'block', 'important');
                shell.style.setProperty('visibility', 'visible', 'important');
              }
              const mainRect = mainFrame.getBoundingClientRect();
              if (mainRect.width < 1 || mainRect.height < 1) {
                fillParent(mainFrame);
                mainFrame.style.setProperty('width', '100%', 'important');
                mainFrame.style.setProperty('height', '100%', 'important');
              }

              const body = document.body;
              if (body && !body.getAttribute('data-lotus-prev-overflow')) {
                body.setAttribute('data-lotus-prev-overflow', body.style.overflow || '');
                body.style.overflow = 'hidden';
              }
              document.documentElement.setAttribute('data-lotus-crop-active', '1');
              return gameOk || !!mainFrame;
            })()
            """);
    }

    /// <summary>WPF WebView DIP size ≈ CSS px at 100% zoom.</summary>
    public (double CssW, double CssH) GetViewportCssSize()
    {
        if (_webView is null)
            return (0, 0);
        return (Math.Max(0, _webView.ActualWidth), Math.Max(0, _webView.ActualHeight));
    }

    /// <summary>
    /// mn102 only: force centered letterbox of native 1200×674 game iframe.
    /// Never uses fillParent/100% stretch. Returns file-ready diagnostics line.
    /// </summary>
    public async Task<(bool Ok, string Diagnostics)> CropMn102LetterboxAsync(
        double viewportCssWidth = 0,
        double viewportCssHeight = 0)
    {
        await EnsureCoreAsync();
        if (viewportCssWidth < 1 || viewportCssHeight < 1)
        {
            var (w, h) = GetViewportCssSize();
            viewportCssWidth = w;
            viewportCssHeight = h;
        }

        // Culture-invariant numbers for JS
        var vwJs = viewportCssWidth.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var vhJs = viewportCssHeight.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        var raw = await ExecuteScriptAsync($$"""
            (() => {
              const DESIGN_W = 1200;
              const DESIGN_H = 674;
              const wpfW = {{vwJs}};
              const wpfH = {{vhJs}};

              function mark(el) {
                if (!el || el.getAttribute('data-lotus-crop-node') === '1') return;
                el.setAttribute('data-lotus-prev-style', el.getAttribute('style') || '');
                el.setAttribute('data-lotus-crop-node', '1');
              }
              function diag(path, extra) {
                const o = Object.assign({
                  path: path,
                  ok: false,
                  wpfW: wpfW, wpfH: wpfH,
                  jsInnerW: window.innerWidth, jsInnerH: window.innerHeight,
                  designW: DESIGN_W, designH: DESIGN_H,
                  mode: document.documentElement.getAttribute('data-lotus-crop-mode') || ''
                }, extra || {});
                return JSON.stringify(o);
              }

              // Always re-enter — never stuck on prior crop-active / fillParent
              document.documentElement.removeAttribute('data-lotus-crop-active');

              // Hide site chrome (mn102)
              const hideSel = 'header.header, .navbar, .navbar-bottom, .footer_wrap, .under-navbar, .v-navigation-drawer';
              document.querySelectorAll(hideSel).forEach(el => {
                if (el.getAttribute('data-lotus-hide') === '1') return;
                el.setAttribute('data-lotus-prev-style', el.getAttribute('style') || '');
                el.setAttribute('data-lotus-hide', '1');
                el.style.setProperty('display', 'none', 'important');
              });

              let frame = document.querySelector("iframe[name='stream_frm']")
                || document.querySelector("iframe[src*='play.lotusgm.net']");
              if (!frame) {
                // Prefer iframe already inside our letterbox/reparented shell
                const shell0 = document.querySelector('[data-lotus-reparented="1"]');
                if (shell0) frame = shell0.querySelector('iframe');
              }
              if (!frame) {
                return diag('no-frame', { msg: 'stream_frm not found' });
              }

              const name = String(frame.getAttribute('name') || '');
              const src = String(frame.getAttribute('src') || '');

              // Shell: reparented container or create stage
              let shell = document.querySelector('[data-lotus-reparented="1"]')
                || frame.closest('.mini-game-frame-container')
                || frame.closest('.scaled-iframe-wrapper')
                || frame.parentElement;
              if (!shell) {
                return diag('no-shell', { name: name, src: src.slice(0, 80) });
              }

              if (shell.parentElement !== document.body) {
                const ph = document.getElementById('lotus-crop-placeholder')
                  || document.querySelector('[data-lotus-placeholder="1"]');
                if (!ph) {
                  const placeholder = document.createElement('div');
                  placeholder.id = 'lotus-crop-placeholder';
                  placeholder.setAttribute('data-lotus-placeholder', '1');
                  placeholder.style.cssText = 'display:none!important;';
                  shell.parentElement.insertBefore(placeholder, shell);
                }
                shell.setAttribute('data-lotus-reparented', '1');
                document.body.appendChild(shell);
              }

              mark(shell);
              shell.style.setProperty('position', 'fixed', 'important');
              shell.style.setProperty('top', '0', 'important');
              shell.style.setProperty('left', '0', 'important');
              shell.style.setProperty('right', '0', 'important');
              shell.style.setProperty('bottom', '0', 'important');
              shell.style.setProperty('width', '100%', 'important');
              shell.style.setProperty('height', '100%', 'important');
              shell.style.setProperty('max-width', 'none', 'important');
              shell.style.setProperty('max-height', 'none', 'important');
              shell.style.setProperty('margin', '0', 'important');
              shell.style.setProperty('z-index', '99999', 'important');
              shell.style.setProperty('overflow', 'hidden', 'important');
              shell.style.setProperty('background', '#000', 'important');
              shell.style.setProperty('display', 'block', 'important');

              // Prefer WPF-measured size; fall back to shell client box
              const shellW = shell.clientWidth || 0;
              const shellH = shell.clientHeight || 0;
              const vw = Math.max(1, wpfW > 1 ? wpfW : shellW || window.innerWidth || DESIGN_W);
              const vh = Math.max(1, wpfH > 1 ? wpfH : shellH || window.innerHeight || DESIGN_H);

              const scale = Math.min(vw / DESIGN_W, vh / DESIGN_H);
              const dispW = Math.max(1, Math.floor(DESIGN_W * scale));
              const dispH = Math.max(1, Math.floor(DESIGN_H * scale));
              const ox = Math.max(0, Math.floor((vw - dispW) / 2));
              const oy = Math.max(0, Math.floor((vh - dispH) / 2));

              let host = shell.querySelector('[data-lotus-letterbox="1"]');
              if (!host) {
                host = document.createElement('div');
                host.setAttribute('data-lotus-letterbox', '1');
                host.setAttribute('data-lotus-crop-node', '1');
                shell.appendChild(host);
              }
              mark(host);
              host.style.setProperty('position', 'absolute', 'important');
              host.style.setProperty('left', ox + 'px', 'important');
              host.style.setProperty('top', oy + 'px', 'important');
              host.style.setProperty('width', dispW + 'px', 'important');
              host.style.setProperty('height', dispH + 'px', 'important');
              host.style.setProperty('overflow', 'hidden', 'important');
              host.style.setProperty('margin', '0', 'important');
              host.style.setProperty('padding', '0', 'important');
              host.style.setProperty('background', '#000', 'important');
              host.style.setProperty('z-index', '2', 'important');

              if (frame.parentElement !== host)
                host.appendChild(frame);

              Array.from(shell.children).forEach(ch => {
                if (ch === host) return;
                mark(ch);
                ch.style.setProperty('display', 'none', 'important');
              });

              frame.setAttribute('data-lotus-design-w', String(DESIGN_W));
              frame.setAttribute('data-lotus-design-h', String(DESIGN_H));
              try { frame.removeAttribute('scrolling'); } catch (_) {}
              frame.scrolling = 'no';

              mark(frame);
              frame.style.setProperty('display', 'block', 'important');
              frame.style.setProperty('visibility', 'visible', 'important');
              frame.style.setProperty('opacity', '1', 'important');
              frame.style.setProperty('position', 'absolute', 'important');
              frame.style.setProperty('top', '0', 'important');
              frame.style.setProperty('left', '0', 'important');
              frame.style.setProperty('right', 'auto', 'important');
              frame.style.setProperty('bottom', 'auto', 'important');
              frame.style.setProperty('width', DESIGN_W + 'px', 'important');
              frame.style.setProperty('height', DESIGN_H + 'px', 'important');
              frame.style.setProperty('max-width', 'none', 'important');
              frame.style.setProperty('max-height', 'none', 'important');
              frame.style.setProperty('margin', '0', 'important');
              frame.style.setProperty('border', '0', 'important');
              frame.style.setProperty('transform', 'scale(' + scale + ')', 'important');
              frame.style.setProperty('-webkit-transform', 'scale(' + scale + ')', 'important');
              frame.style.setProperty('transform-origin', 'top left', 'important');
              frame.style.setProperty('-webkit-transform-origin', 'top left', 'important');
              frame.style.setProperty('pointer-events', 'auto', 'important');
              frame.style.setProperty('overflow', 'hidden', 'important');

              const body = document.body;
              if (body && !body.getAttribute('data-lotus-prev-overflow')) {
                body.setAttribute('data-lotus-prev-overflow', body.style.overflow || '');
                body.style.overflow = 'hidden';
              }
              document.documentElement.setAttribute('data-lotus-crop-active', '1');
              document.documentElement.setAttribute('data-lotus-crop-mode', 'mn102-letterbox');

              const fr = frame.getBoundingClientRect();
              const hr = host.getBoundingClientRect();
              const sr = shell.getBoundingClientRect();
              const tf = frame.style.getPropertyValue('transform') || frame.style.transform || '';

              return diag('letterbox', {
                ok: true,
                name: name,
                src: src.slice(0, 96),
                shellW: shellW, shellH: shellH,
                vw: vw, vh: vh,
                scale: scale,
                dispW: dispW, dispH: dispH,
                ox: ox, oy: oy,
                shellRect: [Math.round(sr.x), Math.round(sr.y), Math.round(sr.width), Math.round(sr.height)],
                hostRect: [Math.round(hr.x), Math.round(hr.y), Math.round(hr.width), Math.round(hr.height)],
                iframeRect: [Math.round(fr.x), Math.round(fr.y), Math.round(fr.width), Math.round(fr.height)],
                transform: tf,
                mode: 'mn102-letterbox'
              });
            })()
            """);

        var json = UnwrapJsonResult(raw);
        var ok = false;
        var line = "mn102-crop: (empty)";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            line = FormatMn102CropDiag(root);
        }
        catch (Exception ex)
        {
            line = $"mn102-crop: parse-fail raw={Truncate(raw, 200)} err={ex.Message}";
        }

        return (ok, line);
    }

    /// <summary>
    /// sho-001 / sho-005 Vue: letterbox native 1024×558 iframe after clearing the site scale wrapper.
    /// Betting slip stays in the DOM so JS clicks still work.
    /// </summary>
    public async Task<(bool Ok, string Diagnostics)> CropSho001LetterboxAsync(
        double viewportCssWidth = 0,
        double viewportCssHeight = 0)
    {
        await EnsureCoreAsync();
        if (viewportCssWidth < 1 || viewportCssHeight < 1)
        {
            var (w, h) = GetViewportCssSize();
            viewportCssWidth = w;
            viewportCssHeight = h;
        }

        var vwJs = viewportCssWidth.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var vhJs = viewportCssHeight.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        var raw = await ExecuteScriptAsync($$"""
            (() => {
              const DESIGN_W = 1024;
              const DESIGN_H = 558;
              const wpfW = {{vwJs}};
              const wpfH = {{vhJs}};

              function mark(el) {
                if (!el || el.getAttribute('data-lotus-crop-node') === '1') return;
                el.setAttribute('data-lotus-prev-style', el.getAttribute('style') || '');
                el.setAttribute('data-lotus-crop-node', '1');
              }
              function diag(path, extra) {
                const o = Object.assign({
                  path: path,
                  ok: false,
                  wpfW: wpfW, wpfH: wpfH,
                  jsInnerW: window.innerWidth, jsInnerH: window.innerHeight,
                  designW: DESIGN_W, designH: DESIGN_H,
                  mode: document.documentElement.getAttribute('data-lotus-crop-mode') || ''
                }, extra || {});
                return JSON.stringify(o);
              }

              document.documentElement.removeAttribute('data-lotus-crop-active');

              const hideSel = '.app-header, header.app-header, .left-sidebar, .mini-game-tabs, .route-refresh-bar, .app-header__notice';
              document.querySelectorAll(hideSel).forEach(el => {
                if (el.getAttribute('data-lotus-hide') === '1') return;
                el.setAttribute('data-lotus-prev-style', el.getAttribute('style') || '');
                el.setAttribute('data-lotus-hide', '1');
                el.style.setProperty('display', 'none', 'important');
              });

              let frame = document.querySelector('iframe.mini-game-frame__iframe')
                || document.querySelector('.mini-game-frame iframe');
              if (!frame) {
                return diag('no-frame', { msg: 'mini-game-frame iframe not found' });
              }

              const src = String(frame.getAttribute('src') || '');
              let shell = document.querySelector('[data-lotus-reparented="1"]')
                || frame.closest('.mini-game-frame')
                || frame.closest('.mini-game-desktop__left')
                || frame.parentElement;
              if (!shell) {
                return diag('no-shell', { src: src.slice(0, 80) });
              }

              if (shell.parentElement !== document.body) {
                const ph = document.getElementById('lotus-crop-placeholder')
                  || document.querySelector('[data-lotus-placeholder="1"]');
                if (!ph) {
                  const placeholder = document.createElement('div');
                  placeholder.id = 'lotus-crop-placeholder';
                  placeholder.setAttribute('data-lotus-placeholder', '1');
                  placeholder.style.cssText = 'display:none!important;';
                  shell.parentElement.insertBefore(placeholder, shell);
                }
                shell.setAttribute('data-lotus-reparented', '1');
                document.body.appendChild(shell);
              }

              mark(shell);
              shell.style.setProperty('position', 'fixed', 'important');
              shell.style.setProperty('top', '0', 'important');
              shell.style.setProperty('left', '0', 'important');
              shell.style.setProperty('right', '0', 'important');
              shell.style.setProperty('bottom', '0', 'important');
              shell.style.setProperty('width', '100%', 'important');
              shell.style.setProperty('height', '100%', 'important');
              shell.style.setProperty('max-width', 'none', 'important');
              shell.style.setProperty('max-height', 'none', 'important');
              shell.style.setProperty('margin', '0', 'important');
              shell.style.setProperty('z-index', '99999', 'important');
              shell.style.setProperty('overflow', 'hidden', 'important');
              shell.style.setProperty('background', '#000', 'important');
              shell.style.setProperty('display', 'block', 'important');
              shell.style.setProperty('transform', 'none', 'important');

              const mask = shell.querySelector('.mini-game-frame__mask')
                || document.querySelector('.mini-game-frame__mask');
              if (mask) {
                mark(mask);
                mask.style.setProperty('display', 'none', 'important');
              }

              const wrapper = shell.querySelector('.mini-game-frame__wrapper')
                || (frame.parentElement && frame.parentElement.parentElement);
              if (wrapper) {
                mark(wrapper);
                wrapper.style.setProperty('position', 'absolute', 'important');
                wrapper.style.setProperty('inset', '0', 'important');
                wrapper.style.setProperty('left', '0', 'important');
                wrapper.style.setProperty('top', '0', 'important');
                wrapper.style.setProperty('width', '100%', 'important');
                wrapper.style.setProperty('height', '100%', 'important');
                wrapper.style.setProperty('overflow', 'hidden', 'important');
                wrapper.style.setProperty('transform', 'none', 'important');
              }

              const scaler = frame.parentElement;
              const shellW = shell.clientWidth || 0;
              const shellH = shell.clientHeight || 0;
              const vw = Math.max(1, wpfW > 1 ? wpfW : shellW || window.innerWidth || DESIGN_W);
              const vh = Math.max(1, wpfH > 1 ? wpfH : shellH || window.innerHeight || DESIGN_H);
              const scale = Math.min(vw / DESIGN_W, vh / DESIGN_H);
              const dispW = Math.max(1, Math.floor(DESIGN_W * scale));
              const dispH = Math.max(1, Math.floor(DESIGN_H * scale));
              const ox = Math.max(0, Math.floor((vw - dispW) / 2));
              const oy = Math.max(0, Math.floor((vh - dispH) / 2));

              if (scaler && scaler !== shell && scaler !== wrapper) {
                mark(scaler);
                scaler.style.setProperty('position', 'absolute', 'important');
                scaler.style.setProperty('left', ox + 'px', 'important');
                scaler.style.setProperty('top', oy + 'px', 'important');
                scaler.style.setProperty('width', DESIGN_W + 'px', 'important');
                scaler.style.setProperty('height', DESIGN_H + 'px', 'important');
                scaler.style.setProperty('max-width', 'none', 'important');
                scaler.style.setProperty('max-height', 'none', 'important');
                scaler.style.setProperty('margin', '0', 'important');
                scaler.style.setProperty('transform', 'scale(' + scale + ')', 'important');
                scaler.style.setProperty('-webkit-transform', 'scale(' + scale + ')', 'important');
                scaler.style.setProperty('transform-origin', 'top left', 'important');
                scaler.style.setProperty('-webkit-transform-origin', 'top left', 'important');
              }

              mark(frame);
              frame.style.setProperty('display', 'block', 'important');
              frame.style.setProperty('visibility', 'visible', 'important');
              frame.style.setProperty('opacity', '1', 'important');
              frame.style.setProperty('position', 'absolute', 'important');
              frame.style.setProperty('top', '0', 'important');
              frame.style.setProperty('left', '0', 'important');
              frame.style.setProperty('width', DESIGN_W + 'px', 'important');
              frame.style.setProperty('height', DESIGN_H + 'px', 'important');
              frame.style.setProperty('max-width', 'none', 'important');
              frame.style.setProperty('max-height', 'none', 'important');
              frame.style.setProperty('margin', '0', 'important');
              frame.style.setProperty('border', '0', 'important');
              frame.style.setProperty('transform', 'none', 'important');
              frame.style.setProperty('pointer-events', 'auto', 'important');

              const body = document.body;
              if (body && !body.getAttribute('data-lotus-prev-overflow')) {
                body.setAttribute('data-lotus-prev-overflow', body.style.overflow || '');
                body.style.overflow = 'hidden';
              }
              document.documentElement.setAttribute('data-lotus-crop-active', '1');
              document.documentElement.setAttribute('data-lotus-crop-mode', 'sho001-letterbox');

              const fr = frame.getBoundingClientRect();
              const sr = shell.getBoundingClientRect();
              return diag('letterbox', {
                ok: fr.width > 0 && fr.height > 0,
                src: src.slice(0, 96),
                shellW: shellW, shellH: shellH,
                vw: vw, vh: vh,
                scale: scale,
                dispW: dispW, dispH: dispH,
                ox: ox, oy: oy,
                shellRect: [Math.round(sr.x), Math.round(sr.y), Math.round(sr.width), Math.round(sr.height)],
                iframeRect: [Math.round(fr.x), Math.round(fr.y), Math.round(fr.width), Math.round(fr.height)],
                mode: 'sho001-letterbox'
              });
            })()
            """);

        var json = UnwrapJsonResult(raw);
        var ok = false;
        var line = "sho001-crop: (empty)";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            line = FormatSho001CropDiag(root);
        }
        catch (Exception ex)
        {
            line = $"sho001-crop: parse-fail raw={Truncate(raw, 200)} err={ex.Message}";
        }

        return (ok, line);
    }

    public async Task<(bool Ok, string Diagnostics)> EnsureSho001LetterboxWithDiagAsync(
        double viewportCssWidth = 0,
        double viewportCssHeight = 0) =>
        await CropSho001LetterboxAsync(viewportCssWidth, viewportCssHeight);

    private static string FormatSho001CropDiag(JsonElement root)
    {
        string G(string name) =>
            root.TryGetProperty(name, out var p)
                ? p.ValueKind switch
                {
                    JsonValueKind.Number => p.TryGetDouble(out var d) ? d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : p.ToString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.String => p.GetString() ?? "",
                    JsonValueKind.Array => p.ToString(),
                    _ => p.ToString()
                }
                : "?";

        return
            $"sho001-crop path={G("path")} ok={G("ok")} " +
            $"wpf={G("wpfW")}x{G("wpfH")} jsInner={G("jsInnerW")}x{G("jsInnerH")} shellClient={G("shellW")}x{G("shellH")} " +
            $"use={G("vw")}x{G("vh")} design={G("designW")}x{G("designH")} scale={G("scale")} " +
            $"disp={G("dispW")}x{G("dispH")} ox={G("ox")} oy={G("oy")} " +
            $"shellRect={G("shellRect")} iframeRect={G("iframeRect")} " +
            $"mode={G("mode")} src={G("src")}";
    }

    /// <summary>Back-compat wrapper used by MainViewModel poll maintain.</summary>
    public async Task<bool> EnsureMn102FitScaleCropAsync(double viewportCssWidth = 0, double viewportCssHeight = 0)
    {
        var (ok, _) = await CropMn102LetterboxAsync(viewportCssWidth, viewportCssHeight);
        return ok;
    }

    public async Task<(bool Ok, string Diagnostics)> EnsureMn102LetterboxWithDiagAsync(
        double viewportCssWidth = 0,
        double viewportCssHeight = 0) =>
        await CropMn102LetterboxAsync(viewportCssWidth, viewportCssHeight);

    private static string FormatMn102CropDiag(JsonElement root)
    {
        string G(string name) =>
            root.TryGetProperty(name, out var p)
                ? p.ValueKind switch
                {
                    JsonValueKind.Number => p.TryGetDouble(out var d) ? d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : p.ToString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.String => p.GetString() ?? "",
                    JsonValueKind.Array => p.ToString(),
                    _ => p.ToString()
                }
                : "?";

        return
            $"mn102-crop path={G("path")} ok={G("ok")} " +
            $"wpf={G("wpfW")}x{G("wpfH")} jsInner={G("jsInnerW")}x{G("jsInnerH")} shellClient={G("shellW")}x{G("shellH")} " +
            $"use={G("vw")}x{G("vh")} design={G("designW")}x{G("designH")} scale={G("scale")} " +
            $"disp={G("dispW")}x{G("dispH")} ox={G("ox")} oy={G("oy")} " +
            $"shellRect={G("shellRect")} hostRect={G("hostRect")} iframeRect={G("iframeRect")} " +
            $"transform={G("transform")} mode={G("mode")} name={G("name")} src={G("src")}";
    }

    private static string UnwrapJsonResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
            return "";
        var text = raw.Trim();
        if (text.StartsWith('"'))
        {
            try { text = JsonSerializer.Deserialize<string>(text) ?? text; }
            catch { /* keep */ }
        }
        return text;
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>Restores styles / reparent / chrome hide from crop methods.</summary>
    public async Task RestoreGameViewAsync()
    {
        await EnsureCoreAsync();
        await EvalBoolAsync("""
            (() => {
              function tryDoc(iframe) {
                try { return iframe.contentDocument || iframe.contentWindow?.document || null; }
                catch (_) { return null; }
              }
              function collectDocs(rootDoc, out) {
                out.push(rootDoc);
                const frames = rootDoc.querySelectorAll('iframe');
                for (const f of frames) {
                  const d = tryDoc(f);
                  if (d) collectDocs(d, out);
                }
              }
              function restoreEl(el) {
                const prev = el.getAttribute('data-lotus-prev-style');
                if (prev !== null) {
                  if (prev === '') el.removeAttribute('style');
                  else el.setAttribute('style', prev);
                }
                el.removeAttribute('data-lotus-prev-style');
                el.removeAttribute('data-lotus-crop-node');
                el.removeAttribute('data-lotus-prev-iframe-style');
                el.removeAttribute('data-lotus-cropped');
                el.removeAttribute('data-lotus-hide');
                el.removeAttribute('data-lotus-reparented');
              }

              // Unwrap mn102 letterbox host → put iframe back under shell first
              document.querySelectorAll('[data-lotus-letterbox="1"]').forEach(host => {
                const parent = host.parentElement;
                if (!parent) { host.remove(); return; }
                while (host.firstChild)
                  parent.insertBefore(host.firstChild, host);
                host.remove();
              });

              // Move shell back before placeholder
              const shell = document.querySelector('[data-lotus-reparented="1"]');
              const ph = document.getElementById('lotus-crop-placeholder')
                || document.querySelector('[data-lotus-placeholder="1"]');
              if (shell && ph && ph.parentElement) {
                ph.parentElement.insertBefore(shell, ph);
                ph.remove();
              } else if (ph) {
                ph.remove();
              }

              const docs = [];
              collectDocs(document, docs);
              for (const doc of docs) {
                const nodes = Array.from(doc.querySelectorAll(
                  '[data-lotus-crop-node="1"], [data-lotus-cropped="1"], [data-lotus-hide="1"]'));
                if (doc.documentElement?.getAttribute('data-lotus-crop-node') === '1')
                  nodes.push(doc.documentElement);
                if (doc.body?.getAttribute('data-lotus-crop-node') === '1')
                  nodes.push(doc.body);
                for (const el of nodes) restoreEl(el);
              }

              const body = document.body;
              if (body && body.hasAttribute('data-lotus-prev-overflow')) {
                body.style.overflow = body.getAttribute('data-lotus-prev-overflow') || '';
                body.removeAttribute('data-lotus-prev-overflow');
              }
              document.documentElement.removeAttribute('data-lotus-crop-active');
              document.documentElement.removeAttribute('data-lotus-crop-mode');
              document.querySelectorAll('[data-lotus-design-w],[data-lotus-design-h]').forEach(el => {
                el.removeAttribute('data-lotus-design-w');
                el.removeAttribute('data-lotus-design-h');
              });
              return true;
            })()
            """);
    }

    public async Task<string> ExecuteScriptAsync(string script)
    {
        await EnsureCoreAsync();
        return await _webView!.CoreWebView2.ExecuteScriptAsync(script);
    }

    private async Task<string> EvalRawAsync(string expression)
    {
        var raw = await ExecuteScriptAsync(expression);
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
            return string.Empty;
        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? raw.Trim('"');
        }
        catch
        {
            return raw.Trim('"');
        }
    }

    private async Task<bool> EvalBoolAsync(string iifeScript)
    {
        var raw = await ExecuteScriptAsync(iifeScript);
        if (string.IsNullOrWhiteSpace(raw) || raw == "null")
            return false;
        if (bool.TryParse(raw, out var b))
            return b;
        try
        {
            return JsonSerializer.Deserialize<bool>(raw);
        }
        catch
        {
            return raw.Contains("true", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string EscapeJs(string value) =>
        (value ?? string.Empty)
            .Replace("\\", "\\\\")
            .Replace("'", "\\'")
            .Replace("\r", "")
            .Replace("\n", "\\n");
}
