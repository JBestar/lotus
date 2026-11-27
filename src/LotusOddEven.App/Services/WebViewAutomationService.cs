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
        var gameSel = EscapeJs(gameIframeSelector ?? "iframe[src*='lotus.livevd.com'], iframe[src*='/oe']");
        var shellSel = EscapeJs(shellSelector ?? "#game_iframe");
        var shellFb = EscapeJs(shellFallback ?? "#mini_screen");
        var mainSel = EscapeJs("iframe[name='mainFrame'], #mini_screen > iframe, #mini_screen iframe");
        var wrapSel = EscapeJs(".iframewrap");
        var hideSel = EscapeJs(
            ".header-arr, #leftmenu, #rightmenu, .footer, .footer.only_pc, .hader_top_arr, .top-up-arrow");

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

              if (document.documentElement.getAttribute('data-lotus-crop-active') === '1')
                return true;

              hideChrome();

              let shell = document.querySelector('{{shellSel}}')
                || document.querySelector('{{shellFb}}');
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

              const mainFrame = (mini || shell).querySelector('{{mainSel}}')
                || document.querySelector('{{mainSel}}');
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

    /// <summary>Restores styles / reparent / chrome hide from <see cref="CropGameViewAsync"/>.</summary>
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
