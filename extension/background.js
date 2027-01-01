// DTW Browser Bridge — MV3 Service Worker
// Bridges DTW Book Publisher (http://127.0.0.1:5215) directly into the user's
// ALREADY-OPEN, ALREADY-LOGGED-IN Chrome window (zero separate browser windows).

const BRIDGE_BASE = 'http://127.0.0.1:5215';
let busy = false;

async function postJson(path, payload) {
  const res = await fetch(`${BRIDGE_BASE}${path}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  });
  return res.ok ? res.json().catch(() => ({})) : null;
}

async function getJson(path) {
  const res = await fetch(`${BRIDGE_BASE}${path}`, { method: 'GET' });
  return res.ok ? res.json().catch(() => null) : null;
}

async function sendHeartbeat() {
  try {
    const tabs = await chrome.tabs.query({});
    const summary = tabs
      .filter((t) => typeof t.url === 'string' && (
        t.url.startsWith('https://gemini.google.com') ||
        t.url.startsWith('https://chatgpt.com') ||
        t.url.startsWith('https://claude.ai') ||
        t.url.startsWith('https://kdp.amazon.com') ||
        t.url.startsWith('https://kdpreports.amazon.com')
      ))
      .map((t) => ({
        id: t.id || 0,
        title: t.title || '',
        url: (t.url || '').split('?')[0],
        active: Boolean(t.active),
      }));

    await postJson('/api/extension/heartbeat', {
      version: '1.2.0',
      tabs: summary,
    });
  } catch {
    // DTW Book Publisher host may not be running right now.
  }
}

async function getOrOpenTabInCurrentWindow(urlPrefix, targetUrl) {
  const tabs = await chrome.tabs.query({});
  const match = tabs.find((t) => typeof t.url === 'string' && t.url.startsWith(urlPrefix));
  if (match && match.id) {
    await chrome.tabs.update(match.id, { active: true });
    if (match.windowId) {
      await chrome.windows.update(match.windowId, { focused: true }).catch(() => {});
    }
    return match;
  }

  const created = await chrome.tabs.create({ url: targetUrl, active: true });
  await waitForTabComplete(created.id, 15000);
  return created;
}

function waitForTabComplete(tabId, timeoutMs) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => {
      chrome.tabs.onUpdated.removeListener(listener);
      resolve();
    }, timeoutMs);

    function listener(updatedId, info) {
      if (updatedId === tabId && info.status === 'complete') {
        clearTimeout(timer);
        chrome.tabs.onUpdated.removeListener(listener);
        setTimeout(resolve, 1200);
      }
    }
    chrome.tabs.onUpdated.addListener(listener);
  });
}

async function runGeminiScript(tabId, action, promptText) {
  const [{ result }] = await chrome.scripting.executeScript({
    target: { tabId },
    args: [action, promptText || ''],
    func: async (mode, prompt) => {
      const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

      function findComposer() {
        return (
          document.querySelector('rich-textarea div[contenteditable="true"]') ||
          document.querySelector('div[contenteditable="true"][role="textbox"]') ||
          document.querySelector('textarea')
        );
      }

      function setComposerText(el, text) {
        el.focus();
        if (el.tagName === 'TEXTAREA') {
          const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value')?.set;
          if (setter) setter.call(el, text);
          else el.value = text;
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          return;
        }
        try {
          const sel = window.getSelection();
          const range = document.createRange();
          range.selectNodeContents(el);
          sel.removeAllRanges();
          sel.addRange(range);
          if (document.execCommand && document.execCommand('insertText', false, text)) {
            el.dispatchEvent(new Event('input', { bubbles: true }));
            return;
          }
        } catch {}
        el.textContent = text;
        el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
      }

      async function clickSendWithRetry() {
        const selectors = [
          'button[aria-label*="Send message" i]',
          'button[aria-label*="Send" i]',
          'button[data-testid="send-button"]',
          'button.send-button',
        ];
        for (let attempt = 0; attempt < 6; attempt++) {
          for (const sel of selectors) {
            const btn = document.querySelector(sel);
            const disabled = !btn || btn.disabled || btn.getAttribute('aria-disabled') === 'true';
            if (btn && !disabled) {
              btn.click();
              return true;
            }
          }
          await sleep(250);
        }
        return false;
      }

      function getTopLevelResponses() {
        const primary = Array.from(document.querySelectorAll('model-response'));
        if (primary.length > 0) return primary;
        const secondary = Array.from(document.querySelectorAll('message-content'));
        if (secondary.length > 0) return secondary;
        return Array.from(document.querySelectorAll('.model-response-text'));
      }

      function extractResponseText(node) {
        if (!node) return '';
        const contentRoot =
          node.querySelector('message-content .markdown, message-content, .model-response-text, .markdown') || node;
        const clone = contentRoot.cloneNode(true);
        // Strip Gemini's "Copy code" UI chrome and collapsible thinking panels so JSON extracts cleanly
        clone.querySelectorAll('button, .code-block-decoration, .thought-panel, model-thoughts, .buttons').forEach((n) => n.remove());
        const raw = (clone.innerText || clone.textContent || '').trim();
        return raw.replace(/^\s*json\s*\n\s*copy\s+code\s*\n/i, '').trim();
      }

      function isGeminiGenerating() {
        const stopSelectors = [
          'button[aria-label*="Stop" i]',
          'button[mattooltip*="Stop" i]',
          'button[data-testid="stop-button"]',
          '.stop-icon',
          'mat-icon[fonticon="stop"]',
        ];
        for (const sel of stopSelectors) {
          const el = document.querySelector(sel);
          if (el && el.offsetParent !== null) return true;
        }
        return Boolean(document.querySelector('model-response[aria-busy="true"], [aria-busy="true"] .loading-indicator'));
      }

      function getGeneratedImages() {
        return Array.from(document.querySelectorAll('message-content img, model-response img, .model-response-text img, img')).filter((img) => {
          const src = img.currentSrc || img.src || '';
          const bigEnough = img.naturalWidth >= 256 && img.naturalHeight >= 256;
          const validSrc = src.includes('googleusercontent') || src.startsWith('blob:') || src.startsWith('data:image');
          return bigEnough && validSrc && img.complete;
        });
      }

      async function extractImageDataUrl(img) {
        const src = img.currentSrc || img.src || '';
        if (src.startsWith('data:image')) return src;
        try {
          const res = await fetch(src, { credentials: 'include' });
          if (res.ok) {
            const blob = await res.blob();
            return await new Promise((resolve) => {
              const reader = new FileReader();
              reader.onloadend = () => resolve(typeof reader.result === 'string' ? reader.result : null);
              reader.readAsDataURL(blob);
            });
          }
        } catch {}
        try {
          const canvas = document.createElement('canvas');
          canvas.width = img.naturalWidth;
          canvas.height = img.naturalHeight;
          const ctx = canvas.getContext('2d');
          ctx.drawImage(img, 0, 0);
          return canvas.toDataURL('image/png');
        } catch {
          return null;
        }
      }

      if (mode === 'gemini-capture-existing-cover') {
        const imgs = getGeneratedImages();
        if (imgs.length === 0) {
          return { ok: false, error: 'No generated image found in the open Gemini tab yet.' };
        }
        const dataUrl = await extractImageDataUrl(imgs[imgs.length - 1]);
        return dataUrl
          ? { ok: true, dataUrl }
          : { ok: false, error: 'Could not extract image bytes from Gemini tab.' };
      }

      const composer = findComposer();
      if (!composer) {
        return { ok: false, error: 'Gemini composer not found in your Chrome tab (ensure you are signed in).' };
      }

      const priorResps = getTopLevelResponses();
      const priorCount = priorResps.length;
      const priorLastText = priorCount > 0 ? extractResponseText(priorResps[priorCount - 1]) : '';
      const priorImgCount = getGeneratedImages().length;

      if (prompt) {
        setComposerText(composer, prompt);
        await sleep(350);
      }

      if (mode === 'gemini-prefill') {
        return { ok: true, prefilled: true, reply: '' };
      }

      if (!(await clickSendWithRetry())) {
        composer.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
      }

      if (mode === 'gemini-generate-cover') {
        const deadline = Date.now() + 85000;
        while (Date.now() < deadline) {
          await sleep(1000);
          const imgs = getGeneratedImages();
          if (imgs.length > priorImgCount) {
            const dataUrl = await extractImageDataUrl(imgs[imgs.length - 1]);
            if (dataUrl) return { ok: true, dataUrl };
          }
        }
        return { ok: false, error: 'Cover generation timed out waiting for image in Gemini.' };
      }

      // gemini-ask: wait for new/updated top-level response to complete streaming
      const deadline = Date.now() + 80000;
      let lastText = '';
      let stableSince = 0;
      while (Date.now() < deadline) {
        await sleep(750);
        const resps = getTopLevelResponses();
        if (resps.length === 0) continue;
        const latest = extractResponseText(resps[resps.length - 1]);
        const isNewTurn = resps.length > priorCount || (latest.length >= 25 && latest !== priorLastText);
        if (!isNewTurn || latest.length < 20) continue;
        const generating = isGeminiGenerating();
        if (latest === lastText && !generating) {
          if (!stableSince) stableSince = Date.now();
          const hasBalancedJson = latest.includes('{') && latest.includes('}');
          const neededStableMs = hasBalancedJson ? 1500 : 2400;
          if (Date.now() - stableSince >= neededStableMs) {
            return { ok: true, reply: latest };
          }
        } else {
          lastText = latest;
          stableSince = 0;
        }
      }

      return lastText
        ? { ok: true, reply: lastText }
        : { ok: false, error: 'Timed out waiting for Gemini response in Chrome.' };
    },
  });
  return result || { ok: false, error: 'No result from Chrome tab script.' };
}

async function runGenericAiProviderScript(tabId, provider, mode, promptText) {
  const [{ result }] = await chrome.scripting.executeScript({
    target: { tabId },
    args: [provider, mode, promptText || ''],
    func: async (prov, actionMode, prompt) => {
      const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

      function findComposer() {
        if (prov === 'chatgpt') {
          return (
            document.querySelector('#prompt-textarea') ||
            document.querySelector('div[contenteditable="true"][id*="prompt"]') ||
            document.querySelector('textarea[data-id="root"]') ||
            document.querySelector('div[contenteditable="true"]')
          );
        }
        if (prov === 'claude') {
          return (
            document.querySelector('div.ProseMirror[contenteditable="true"]') ||
            document.querySelector('div[contenteditable="true"][role="textbox"]') ||
            document.querySelector('fieldset div[contenteditable="true"]')
          );
        }
        return (
          document.querySelector('rich-textarea div[contenteditable="true"]') ||
          document.querySelector('div[contenteditable="true"][role="textbox"]') ||
          document.querySelector('textarea')
        );
      }

      function setComposerText(el, text) {
        el.focus();
        if (el.tagName === 'TEXTAREA') {
          const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value')?.set;
          if (setter) setter.call(el, text);
          else el.value = text;
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          return;
        }
        try {
          const sel = window.getSelection();
          const range = document.createRange();
          range.selectNodeContents(el);
          sel.removeAllRanges();
          sel.addRange(range);
          if (document.execCommand && document.execCommand('insertText', false, text)) {
            el.dispatchEvent(new Event('input', { bubbles: true }));
            return;
          }
        } catch {}
        el.textContent = text;
        el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
      }

      async function clickSendWithRetry() {
        const selectors = prov === 'chatgpt'
          ? ['button[data-testid="send-button"]', 'button[aria-label*="Send" i]']
          : prov === 'claude'
            ? ['button[aria-label*="Send Message" i]', 'button[aria-label*="Send" i]', 'button[type="submit"]']
            : ['button[aria-label*="Send message" i]', 'button[aria-label*="Send" i]', 'button[data-testid="send-button"]', 'button.send-button'];
        for (let attempt = 0; attempt < 6; attempt++) {
          for (const sel of selectors) {
            const btn = document.querySelector(sel);
            const disabled = !btn || btn.disabled || btn.getAttribute('aria-disabled') === 'true';
            if (btn && !disabled) {
              btn.click();
              return true;
            }
          }
          await sleep(250);
        }
        return false;
      }

      function getTopLevelResponses() {
        if (prov === 'chatgpt') {
          const primary = Array.from(document.querySelectorAll('[data-message-author-role="assistant"]'));
          return primary.length > 0 ? primary : Array.from(document.querySelectorAll('article .markdown'));
        }
        if (prov === 'claude') {
          const primary = Array.from(document.querySelectorAll('[data-testid="assistant-message"]'));
          return primary.length > 0 ? primary : Array.from(document.querySelectorAll('.font-claude-message, .font-claude-response'));
        }
        const primary = Array.from(document.querySelectorAll('model-response'));
        if (primary.length > 0) return primary;
        const secondary = Array.from(document.querySelectorAll('message-content'));
        return secondary.length > 0 ? secondary : Array.from(document.querySelectorAll('.model-response-text'));
      }

      function extractCleanText(node) {
        if (!node) return '';
        const root = prov === 'gemini'
          ? (node.querySelector('message-content .markdown, message-content, .model-response-text, .markdown') || node)
          : node;
        const clone = root.cloneNode(true);
        clone.querySelectorAll('button, .code-block-decoration, .thought-panel, model-thoughts').forEach((n) => n.remove());
        return (clone.innerText || clone.textContent || '')
          .replace(/^\s*json\s*\n\s*copy\s+code\s*\n/i, '')
          .trim();
      }

      const composer = findComposer();
      if (!composer) {
        return { ok: false, error: `Could not find ${prov} prompt box (make sure you are signed into ${prov} in Chrome, or switch AI provider).` };
      }

      const priorResps = getTopLevelResponses();
      const priorCount = priorResps.length;
      const priorLastText = priorCount > 0 ? extractCleanText(priorResps[priorCount - 1]) : '';
      if (prompt) {
        setComposerText(composer, prompt);
        await sleep(350);
      }

      if (actionMode === 'ai-prefill') {
        return { ok: true, prefilled: true, reply: `Prefilled prompt directly inside your logged-in ${prov} tab.`, error: `provider:${prov}` };
      }

      if (!(await clickSendWithRetry())) {
        composer.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
      }

      const deadline = Date.now() + 85000;
      let lastText = '';
      let stableSince = 0;
      while (Date.now() < deadline) {
        await sleep(750);
        const bodyText = (document.body?.innerText || '').toLowerCase();
        if (bodyText.includes('reached your limit') || bodyText.includes('message limit reached') || bodyText.includes('usage limit reached')) {
          return { ok: false, error: `${prov} reached its free-tier cap. Switch AI Provider to another logged-in tab (Gemini, ChatGPT, or Claude) and try again.` };
        }
        const resps = getTopLevelResponses();
        if (resps.length === 0) continue;
        const latest = extractCleanText(resps[resps.length - 1]);
        const isNewTurn = resps.length > priorCount || (latest.length >= 20 && latest !== priorLastText);
        if (!isNewTurn || latest.length < 15) continue;
        const stopBtn = document.querySelector('button[aria-label*="Stop" i], button[mattooltip*="Stop" i], button[data-testid="stop-button"], .stop-icon');
        const generating = Boolean(stopBtn && stopBtn.offsetParent !== null);
        if (latest === lastText && !generating) {
          if (!stableSince) stableSince = Date.now();
          const hasBalancedJson = latest.includes('{') && latest.includes('}');
          if (Date.now() - stableSince >= (hasBalancedJson ? 1500 : 2300)) {
            return { ok: true, reply: latest, error: `provider:${prov}` };
          }
        } else {
          lastText = latest;
          stableSince = 0;
        }
      }

      return lastText
        ? { ok: true, reply: lastText, error: `provider:${prov}` }
        : { ok: false, error: `Timed out waiting for ${prov} response in Chrome.` };
    },
  });
  return result || { ok: false, error: `No result from ${provider} tab.` };
}

async function resolveProviderTab(requestedMode) {
  const pref = (requestedMode || 'auto').toLowerCase();
  const providerUrls = {
    gemini: { prefix: 'https://gemini.google.com', url: 'https://gemini.google.com/' },
    chatgpt: { prefix: 'https://chatgpt.com', url: 'https://chatgpt.com/' },
    claude: { prefix: 'https://claude.ai', url: 'https://claude.ai/' },
  };

  if (pref !== 'auto' && providerUrls[pref]) {
    const tab = await getOrOpenTabInCurrentWindow(providerUrls[pref].prefix, providerUrls[pref].url);
    return { provider: pref, tab };
  }

  // Auto mode: prefer an ALREADY-OPEN AI tab (gemini -> chatgpt -> claude) so zero extra tabs open
  const tabs = await chrome.tabs.query({});
  for (const name of ['gemini', 'chatgpt', 'claude']) {
    const found = tabs.find((t) => typeof t.url === 'string' && t.url.startsWith(providerUrls[name].prefix));
    if (found && found.id) {
      await chrome.tabs.update(found.id, { active: true });
      if (found.windowId) await chrome.windows.update(found.windowId, { focused: true }).catch(() => {});
      return { provider: name, tab: found };
    }
  }

  const fallback = await getOrOpenTabInCurrentWindow(providerUrls.gemini.prefix, providerUrls.gemini.url);
  return { provider: 'gemini', tab: fallback };
}

async function processNextJob() {
  if (busy) return;
  busy = true;
  try {
    const job = await getJson('/api/extension/next');
    if (!job || !job.id) return;

    let result = { ok: false, error: 'Unsupported job action.' };
    try {
      if (job.action === 'ai-ask' || job.action === 'ai-prefill') {
        const { provider, tab } = await resolveProviderTab(job.mode || 'auto');
        result = await runGenericAiProviderScript(tab.id, provider, job.action, job.prompt || '');
      } else if (job.action === 'gemini-ask' || job.action === 'gemini-prefill' || job.action === 'gemini-generate-cover' || job.action === 'gemini-capture-existing-cover') {
        const tab = await getOrOpenTabInCurrentWindow('https://gemini.google.com', 'https://gemini.google.com/');
        result = await runGeminiScript(tab.id, job.action, job.prompt || '');
      } else if (job.action === 'warmup-tabs') {
        const mode = job.mode || 'write-1tab';
        const gemTab = await getOrOpenTabInCurrentWindow('https://gemini.google.com', 'https://gemini.google.com/');
        if (job.prompt) {
          await runGeminiScript(gemTab.id, 'gemini-prefill', job.prompt).catch(() => {});
        }
        let count = 1;
        if (mode === 'publish-2tab' || mode === 'studio-3tab') {
          await getOrOpenTabInCurrentWindow('https://kdp.amazon.com', 'https://kdp.amazon.com/en_US/bookshelf');
          count++;
        }
        if (mode === 'studio-3tab') {
          await chrome.tabs.create({ url: 'https://gemini.google.com/', active: false });
          count++;
        }
        await chrome.tabs.update(gemTab.id, { active: true });
        result = { ok: true, tabsWarmed: count, reply: `Warmed ${count} tab(s) inside your existing Chrome window.` };
      } else if (job.action === 'kdp-open') {
        await getOrOpenTabInCurrentWindow('https://kdp.amazon.com', 'https://kdp.amazon.com/en_US/bookshelf');
        result = { ok: true, reply: 'Focused Amazon KDP Bookshelf in your Chrome window.' };
      } else if (job.action === 'kdp-draft-run') {
        const book = (() => {
          try { return JSON.parse(job.prompt || '{}'); } catch { return {}; }
        })();
        const tab = await getOrOpenTabInCurrentWindow('https://kdp.amazon.com', 'https://kdp.amazon.com/en_US/bookshelf');

        // Step 1: If on KDP Bookshelf, click "+ Create new title or series" -> format button.
        const [{ result: navStep }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          args: [book.format || 'KindleEbook'],
          func: async (format) => {
            const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
            const url = window.location.href.split('?')[0];
            if (url.includes('ap/signin') || url.includes('ap/mfa')) {
              return { ok: false, error: 'Please sign into Amazon KDP in your Chrome tab first, then click Send to Amazon KDP again.' };
            }

            const isDetailsPage = /title-setup|details|content|pricing/i.test(url) ||
              Boolean(document.querySelector('#data-title, #data-print-book-title, input[name*="title" i], input[type="file"], #data-pricing-print-us-price-input'));
            if (isDetailsPage) {
              return { ok: true, navigated: false, stage: 'wizard' };
            }

            const clickByText = (patterns) => {
              const candidates = Array.from(document.querySelectorAll('a, button, input[type="button"], input[type="submit"], span[role="button"]'));
              for (const pat of patterns) {
                const match = candidates.find((el) => {
                  const text = (el.textContent || el.value || el.getAttribute('aria-label') || '').trim();
                  if (!text || /publish/i.test(text)) return false; // HARD STOP GUARD
                  return pat.test(text);
                });
                if (match) {
                  match.click();
                  return (match.textContent || match.value || '').trim();
                }
              }
              return null;
            };

            const clickedCreate = clickByText([/\+\s*create\s+new\s+title/i, /create\s+new\s+title/i, /^create$/i]);
            if (clickedCreate) {
              await sleep(1600);
            }

            const wantPaperback = /paperback/i.test(format);
            const clickedFormat = clickByText(
              wantPaperback
                ? [/create\s+paperback/i, /paperback/i]
                : [/create\s+ebook/i, /kindle\s+ebook/i]
            );

            return {
              ok: true,
              navigated: Boolean(clickedCreate || clickedFormat),
              clickedCreate: clickedCreate || '',
              clickedFormat: clickedFormat || '',
            };
          },
        });

        if (!navStep || !navStep.ok) {
          result = navStep || { ok: false, error: 'Could not inspect your KDP tab.' };
        } else {
          if (navStep.navigated) {
            await waitForTabComplete(tab.id, 12000);
          }

          // Pre-fetch manuscript & cover bytes if we are on Tab 2 (Content) so DataTransfer can upload them with 0 file pickers
          let manuscriptPayload = null;
          let coverPayload = null;
          if (book.projectId && book.hasManuscript) {
            manuscriptPayload = await getJson(`/api/projects/${encodeURIComponent(book.projectId)}/manuscript-bytes`).catch(() => null);
          }
          if (book.projectId && book.hasCover) {
            coverPayload = await getJson(`/api/projects/${encodeURIComponent(book.projectId)}/cover-bytes`).catch(() => null);
            // For Kindle eBooks, KDP strictly requires JPG/TIFF. Convert WebP/PNG/AVIF covers in-browser via OffscreenCanvas
            // (handles .webp cleanly even where Windows GDI+ cannot decode WebP).
            const wantPaperback = /paperback/i.test(String(book.format || ''));
            if (!wantPaperback && coverPayload && coverPayload.ok && coverPayload.base64 && !coverPayload.isPdf &&
                coverPayload.mimeType !== 'image/jpeg' && coverPayload.mimeType !== 'image/tiff') {
              try {
                const bin = atob(coverPayload.base64);
                const bytes = new Uint8Array(bin.length);
                for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
                const srcBlob = new Blob([bytes], { type: coverPayload.mimeType || 'image/webp' });
                const bmp = await createImageBitmap(srcBlob);
                const canvas = new OffscreenCanvas(bmp.width, bmp.height);
                const ctx = canvas.getContext('2d');
                ctx.drawImage(bmp, 0, 0);
                bmp.close();
                const jpgBlob = await canvas.convertToBlob({ type: 'image/jpeg', quality: 0.94 });
                const jpgBuf = new Uint8Array(await jpgBlob.arrayBuffer());
                let outBin = '';
                const chunk = 0x8000;
                for (let i = 0; i < jpgBuf.length; i += chunk) {
                  outBin += String.fromCharCode(...jpgBuf.subarray(i, i + chunk));
                }
                const baseName = (coverPayload.fileName || 'cover').replace(/\.[^.]+$/, '');
                coverPayload = {
                  ...coverPayload,
                  fileName: `${baseName}.jpg`,
                  mimeType: 'image/jpeg',
                  base64: btoa(outBin),
                };
              } catch {
                // Keep original payload if OffscreenCanvas conversion is unavailable.
              }
            }
          }

          // Step 1b: Commit Description via MAIN-world CKEditor API if on Details tab (MV3 isolated world cannot see window.CKEDITOR)
          let ckEditorMainCommitted = false;
          if (book.descriptionHtml) {
            try {
              const [{ result: ckRes }] = await chrome.scripting.executeScript({
                target: { tabId: tab.id },
                world: 'MAIN',
                args: [book.descriptionHtml],
                func: (html) => {
                  try {
                    if (window.CKEDITOR && window.CKEDITOR.instances) {
                      const keys = Object.keys(window.CKEDITOR.instances);
                      if (keys.length > 0) {
                        const inst = window.CKEDITOR.instances[keys[0]];
                        inst.setData(html);
                        inst.updateElement();
                        inst.fire('change');
                        inst.fire('blur');
                        const ta = document.querySelector('#data-description, #data-print-book-description, textarea[name*="description" i]');
                        if (ta) {
                          ta.dispatchEvent(new Event('input', { bubbles: true }));
                          ta.dispatchEvent(new Event('change', { bubbles: true }));
                          ta.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                        }
                        return true;
                      }
                    }
                  } catch {}
                  return false;
                },
              });
              ckEditorMainCommitted = Boolean(ckRes);
            } catch {
              ckEditorMainCommitted = false;
            }
          }

          // Step 2: Smart Stage-Aware 3-Tab KDP Autopilot (Details + Content + Pricing; HARD STOP before Publish).
          const [{ result: fillRes }] = await chrome.scripting.executeScript({
            target: { tabId: tab.id },
            args: [book, manuscriptPayload, coverPayload, ckEditorMainCommitted],
            func: async (b, msFile, covFile, ckMainOk) => {
              const filled = [];
              const notes = [];
              const url = window.location.href.split('?')[0];

              const findField = (selectors, labelPatterns) => {
                for (const sel of selectors) {
                  const el = document.querySelector(sel);
                  if (el) return el;
                }
                if (Array.isArray(labelPatterns) && labelPatterns.length > 0) {
                  const labels = Array.from(document.querySelectorAll('label'));
                  for (const pat of labelPatterns) {
                    const lbl = labels.find((l) => pat.test((l.textContent || '').trim()));
                    if (lbl) {
                      const forId = lbl.getAttribute('for');
                      if (forId) {
                        const target = document.getElementById(forId);
                        if (target) return target;
                      }
                      const nested = lbl.querySelector('input, textarea, select, [contenteditable="true"]');
                      if (nested) return nested;
                    }
                  }
                }
                return null;
              };

              const setInput = (selectors, value, label, labelPatterns) => {
                if (value === undefined || value === null || value === '') return false;
                const el = findField(selectors, labelPatterns);
                if (!el) return false;
                el.focus();
                if (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') {
                  const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                  const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                  if (setter) setter.call(el, String(value));
                  else el.value = String(value);
                  el.dispatchEvent(new Event('input', { bubbles: true }));
                  el.dispatchEvent(new Event('change', { bubbles: true }));
                  el.dispatchEvent(new Event('blur', { bubbles: true }));
                } else if (el.isContentEditable) {
                  el.innerHTML = String(value);
                  el.dispatchEvent(new Event('input', { bubbles: true }));
                  el.dispatchEvent(new Event('change', { bubbles: true }));
                }
                filled.push(label);
                return true;
              };

              const clickRadioOrCheckbox = (selectors, labelPatterns, label) => {
                const el = findField(selectors, labelPatterns);
                if (!el) return false;
                if (el.type === 'radio' || el.type === 'checkbox') {
                  if (!el.checked) {
                    el.click();
                    el.checked = true;
                    el.dispatchEvent(new Event('change', { bubbles: true }));
                  }
                } else {
                  el.click();
                }
                filled.push(label);
                return true;
              };

              const attachFileViaDataTransfer = (selectors, payload, label) => {
                if (!payload || !payload.ok || !payload.base64) return false;
                for (const sel of selectors) {
                  const input = document.querySelector(sel);
                  if (!input || input.type !== 'file') continue;
                  const bin = atob(payload.base64);
                  const bytes = new Uint8Array(bin.length);
                  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
                  const file = new File([bytes], payload.fileName || 'upload.bin', { type: payload.mimeType || 'application/octet-stream' });
                  const dt = new DataTransfer();
                  dt.items.add(file);
                  input.files = dt.files;
                  input.dispatchEvent(new Event('input', { bubbles: true }));
                  input.dispatchEvent(new Event('change', { bubbles: true }));
                  filled.push(`${label} (${payload.fileName})`);
                  return true;
                }
                return false;
              };

              const clickSafeButton = (regex) => {
                const btns = Array.from(document.querySelectorAll('button, input[type="button"], input[type="submit"], a[role="button"]'));
                const target = btns.find((el) => {
                  const t = (el.textContent || el.value || el.getAttribute('aria-label') || '').trim();
                  if (!t || /publish/i.test(t)) return false; // HARD STOP GUARD: NEVER CLICK PUBLISH
                  return regex.test(t);
                });
                if (target && !target.disabled) {
                  target.click();
                  return (target.textContent || target.value || '').trim();
                }
                return '';
              };

              // === TAB 1: DETAILS ===
              const isDetails = /\/details/i.test(url) || Boolean(document.querySelector('#data-title, #data-print-book-title'));
              if (isDetails) {
                setInput(['#data-title', '#data-print-book-title', 'input[name="data[title]"]', 'input[name*="book_title" i]'], b.title, 'Title', [/^book\s+title/i]);
                setInput(['#data-subtitle', '#data-print-book-subtitle', 'input[name="data[subtitle]"]'], b.subtitle, 'Subtitle', [/^subtitle/i]);
                setInput(['#data-primary-author-first-name', '#data-print-book-primary-author-first-name', 'input[name*="primary_author"][name*="first" i]'], b.authorFirstName, 'Author First Name', [/^first\s+name/i]);
                setInput(['#data-primary-author-last-name', '#data-print-book-primary-author-last-name', 'input[name*="primary_author"][name*="last" i]'], b.authorLastName, 'Author Last Name', [/^last\s+name/i]);

                if (b.descriptionHtml) {
                  let descCommitted = Boolean(ckMainOk);
                  if (descCommitted) {
                    filled.push('Description (CKEditor MAIN)');
                  }
                  // 1) Native CKEditor API fallback if exposed
                  if (!descCommitted) {
                    try {
                      if (window.CKEDITOR && window.CKEDITOR.instances) {
                        const keys = Object.keys(window.CKEDITOR.instances);
                        if (keys.length > 0) {
                          const inst = window.CKEDITOR.instances[keys[0]];
                          inst.setData(b.descriptionHtml);
                          inst.updateElement();
                          inst.fire('change');
                          inst.fire('blur');
                          filled.push('Description (CKEditor)');
                          descCommitted = true;
                        }
                      }
                    } catch {}
                  }

                  // 2) Source-button toggle fallback (guarantees KDP's React state registers the description)
                  if (!descCommitted) {
                    const sourceBtn = document.querySelector('a.cke_button__source, button[title*="Source" i], [aria-label*="Source" i]');
                    if (sourceBtn) {
                      sourceBtn.click();
                      await new Promise((r) => setTimeout(r, 300));
                      const srcArea = document.querySelector('textarea.cke_source, textarea[name*="description" i]');
                      if (srcArea) {
                        const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value')?.set;
                        if (setter) setter.call(srcArea, b.descriptionHtml);
                        else srcArea.value = b.descriptionHtml;
                        srcArea.dispatchEvent(new Event('input', { bubbles: true }));
                        srcArea.dispatchEvent(new Event('change', { bubbles: true }));
                        srcArea.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                        descCommitted = true;
                      }
                      sourceBtn.click();
                      await new Promise((r) => setTimeout(r, 250));
                      if (descCommitted) filled.push('Description (Source Sync)');
                    }
                  }

                  // 3) Direct textarea / iframe fallback
                  if (!descCommitted) {
                    const before = filled.length;
                    setInput(['#data-description', '#data-print-book-description', 'textarea[name*="description" i]', '.cke_editable[contenteditable="true"]'], b.descriptionHtml, 'Description', [/^description/i]);
                    if (filled.length === before) {
                      for (const frame of Array.from(document.querySelectorAll('iframe'))) {
                        try {
                          const doc = frame.contentDocument;
                          const body = doc && (doc.querySelector('.cke_editable, [contenteditable="true"]') || doc.body);
                          if (body && (body.isContentEditable || doc.designMode === 'on')) {
                            body.focus();
                            body.innerHTML = b.descriptionHtml;
                            body.dispatchEvent(new Event('input', { bubbles: true }));
                            body.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                            filled.push('Description (iframe)');
                            break;
                          }
                        } catch {}
                      }
                    }
                  }
                }

                // Auto-tick Publishing Rights: "I own the copyright and I hold necessary publishing rights"
                clickRadioOrCheckbox(
                  ['#non-public-domain', 'input[name="data[is_public_domain]"][value="false"]', 'input[id*="non-public-domain" i]'],
                  [/i own the copyright/i],
                  'Publishing Rights (Own Copyright)'
                );

                // Auto-tick Primary Audience: Sexually Explicit Images or Title (auto-detected from manuscript!)
                const adultSelectors = b.adultContent
                  ? ['#data-is-adult-content-yes', 'input[name="data[is_adult_content]"][value="true"]', 'input[id*="adult"][value="true"]']
                  : ['#data-is-adult-content-no', 'input[name="data[is_adult_content]"][value="false"]', 'input[id*="adult"][value="false"]'];
                if (!clickRadioOrCheckbox(adultSelectors, [], `Adult/Explicit Content (${b.adultContent ? 'Yes' : 'No'})`)) {
                  // Fallback: locate the Sexually Explicit section and click its Yes/No radio
                  const section = Array.from(document.querySelectorAll('section, div, fieldset')).find((el) =>
                    /sexually\s+explicit/i.test(el.textContent || '') && el.querySelectorAll('input[type="radio"]').length >= 2
                  );
                  if (section) {
                    const radios = Array.from(section.querySelectorAll('input[type="radio"]'));
                    const target = radios.find((r) => (b.adultContent ? /true|yes/i : /false|no/i).test(r.value || r.id || '')) || radios[b.adultContent ? 0 : 1];
                    if (target) {
                      target.click();
                      target.checked = true;
                      target.dispatchEvent(new Event('change', { bubbles: true }));
                      filled.push(`Adult/Explicit Content (${b.adultContent ? 'Yes' : 'No'})`);
                    }
                  }
                }

                // Auto-fill all 7 KDP Keyword boxes
                if (Array.isArray(b.keywords)) {
                  b.keywords.slice(0, 7).forEach((kw, idx) => {
                    setInput(
                      [`#data-keywords-${idx}`, `#data-print-book-keywords-${idx}`, `input[name="data[keywords][${idx}]"]`, `input[name*="keyword"][name*="${idx}"]`],
                      kw,
                      `Keyword ${idx + 1}`,
                      []
                    );
                  });
                }

                // Auto-select Primary Marketplace (e.g. Amazon.co.uk or Amazon.com) so Categories & Pricing use the right currency
                if (b.marketplace) {
                  const mpSelect = document.querySelector('select[name*="marketplace" i], select[id*="marketplace" i]');
                  if (mpSelect && mpSelect.tagName === 'SELECT') {
                    const targetMp = String(b.marketplace).toLowerCase();
                    const opt = Array.from(mpSelect.options).find((o) =>
                      (o.textContent || '').toLowerCase().includes(targetMp) ||
                      (o.value || '').toLowerCase().includes(targetMp)
                    );
                    if (opt && mpSelect.value !== opt.value) {
                      mpSelect.value = opt.value;
                      mpSelect.dispatchEvent(new Event('change', { bubbles: true }));
                      mpSelect.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                      filled.push(`Primary Marketplace (${opt.textContent?.trim()})`);
                    }
                  }
                }

                // Auto-tick Release Option: "I am ready to release my book now"
                clickRadioOrCheckbox(
                  ['#data-release-option-immediate', 'input[name="data[release_option]"][value="immediate"]', 'input[id*="release-option-immediate" i]'],
                  [/ready to release my book now/i],
                  'Release Option (Now)'
                );

                // Auto-advance via "Save and Continue" ONLY when Categories are already chosen and no red errors exist; otherwise ALWAYS "Save as Draft"
                const hasCategories = /your title's current categories/i.test(document.body?.innerText || '');
                const hasRedError = Boolean(document.querySelector('.a-alert-error:not(.a-ok-hidden)'));
                if (hasCategories && !hasRedError) {
                  const nextClicked = clickSafeButton(/^save and continue$/i);
                  if (nextClicked) notes.push(`Section complete — auto-clicked "${nextClicked}".`);
                } else {
                  const savedDraft = clickSafeButton(/^save as draft$/i);
                  if (savedDraft) notes.push(`Saved safely via "${savedDraft}".`);
                  if (!hasCategories) {
                    notes.push('Pick 1-3 Categories in KDP, then click Save and Continue (and click Send to KDP again on Tab 2 to auto-upload manuscript + cover + AI disclosure).');
                  }
                }
              }

              // === TAB 2: CONTENT (eBook + Paperback Print) ===
              const isPaperback = /paperback/i.test(String(b.format || '')) || /paperback\s+content/i.test(document.body?.innerText || '');
              const isContent = /\/content/i.test(url) || Boolean(document.querySelector('#data-assets-interior-file-upload-AjaxInput, #data-print-book-publisher-interior-file-upload-AjaxInput, #data-assets-cover-choice-upload')) || /upload a cover you already have|print isbn|paperback manuscript/i.test(document.body?.innerText || '');
              if (isContent) {
                if (isPaperback) {
                  // Paperback 1: Free KDP ISBN
                  if (b.paperback?.useFreeKdpIsbn !== false) {
                    const freeIsbnBtn = Array.from(document.querySelectorAll('button, input[type="button"], a')).find((el) =>
                      /get a free kdp isbn/i.test((el.textContent || el.value || '').trim())
                    );
                    if (freeIsbnBtn && !freeIsbnBtn.disabled) {
                      freeIsbnBtn.click();
                      await new Promise((r) => setTimeout(r, 600));
                      const assignBtn = Array.from(document.querySelectorAll('button, input[type="button"]')).find((el) =>
                        /assign isbn/i.test((el.textContent || el.value || '').trim())
                      );
                      if (assignBtn && !assignBtn.disabled) {
                        assignBtn.click();
                        await new Promise((r) => setTimeout(r, 500));
                      }
                      filled.push('Free KDP ISBN');
                    }
                  }

                  // Paperback 2: Ink & paper type
                  const inkText = String(b.paperback?.inkAndPaperType || 'Black & white interior with cream paper');
                  if (/cream/i.test(inkText)) {
                    clickRadioOrCheckbox([], [/black\s*&\s*white.*cream/i], 'Paper: B&W Cream');
                  } else if (/white/i.test(inkText)) {
                    clickRadioOrCheckbox([], [/black\s*&\s*white.*white/i], 'Paper: B&W White');
                  } else if (/premium/i.test(inkText)) {
                    clickRadioOrCheckbox([], [/premium color/i], 'Paper: Premium Color');
                  } else if (/standard color/i.test(inkText)) {
                    clickRadioOrCheckbox([], [/standard color/i], 'Paper: Standard Color');
                  }

                  // Paperback 3: Trim Size (KDP defaults to 6 x 9 in; open picker only when another trim size is chosen)
                  const trimStr = String(b.paperback?.trimSize || '6 x 9 in').trim();
                  if (!/^6\s*x\s*9/i.test(trimStr)) {
                    const diffSizeBtn = Array.from(document.querySelectorAll('button, a, input[type="button"]')).find((el) =>
                      /select a different size/i.test((el.textContent || el.value || '').trim())
                    );
                    if (diffSizeBtn && !diffSizeBtn.disabled) {
                      diffSizeBtn.click();
                      await new Promise((r) => setTimeout(r, 450));
                      const trimPattern = trimStr.startsWith('5.5') ? /5\.5\s*x\s*8\.5/i : /5\s*x\s*8/i;
                      const sizeMatch = Array.from(document.querySelectorAll('button, label, a, div[role="button"]')).find((el) =>
                        trimPattern.test((el.textContent || '').trim()) && (el.textContent || '').length < 60
                      );
                      if (sizeMatch) {
                        sizeMatch.click();
                        filled.push(`Trim Size: ${trimStr}`);
                        await new Promise((r) => setTimeout(r, 300));
                      }
                    }
                  }

                  // Paperback 4: Bleed & Cover Finish
                  const wantBleed = /bleed/i.test(String(b.paperback?.bleed || 'No Bleed')) && !/^no\s/i.test(String(b.paperback?.bleed || 'No Bleed'));
                  clickRadioOrCheckbox([], [wantBleed ? /^bleed\s*\(pdf only\)/i : /^no bleed$/i], `Bleed: ${wantBleed ? 'Bleed' : 'No Bleed'}`);

                  const wantGlossy = /glossy/i.test(String(b.paperback?.coverFinish || 'Matte'));
                  clickRadioOrCheckbox([], [wantGlossy ? /^glossy$/i : /^matte$/i], `Cover Finish: ${wantGlossy ? 'Glossy' : 'Matte'}`);
                } else {
                  // eBook DRM toggle
                  clickRadioOrCheckbox(
                    b.enableDrm
                      ? ['#data-drm-yes', 'input[name*="drm" i][value="true"]']
                      : ['#data-drm-no', 'input[name*="drm" i][value="false"]'],
                    b.enableDrm
                      ? [/yes,\s*apply digital rights management/i]
                      : [/no,\s*do not apply digital rights management/i],
                    `DRM (${b.enableDrm ? 'Yes' : 'No'})`
                  );
                }

                // Manuscript file upload via DataTransfer (0 file-picker clicks!)
                attachFileViaDataTransfer(
                  ['#data-assets-interior-file-upload-AjaxInput', '#data-print-book-publisher-interior-file-upload-AjaxInput', 'input[type="file"][id*="interior" i]', 'input[type="file"][accept*="doc"]', 'input[type="file"][accept*="pdf"]'],
                  msFile,
                  isPaperback ? 'Paperback Manuscript Upload' : 'Manuscript Upload'
                );

                // Cover choice -> Upload cover (Paperback requires print-ready PDF; eBook takes JPG/TIFF)
                if (covFile && covFile.ok) {
                  const isPdfCover = Boolean(covFile.isPdf) || /\.pdf$/i.test(covFile.fileName || '');
                  if (isPaperback && !isPdfCover) {
                    notes.push('Paperback Note: Direct paperback cover upload requires a full wrap-around print PDF. Use "Launch Cover Creator" in KDP to wrap your front-cover JPG automatically, or attach a print-ready PDF cover.');
                  } else {
                    clickRadioOrCheckbox(
                      ['#data-assets-cover-choice-upload', '#data-print-book-publisher-cover-choice-upload', 'input[type="radio"][value*="UPLOAD" i]', 'input[id*="cover-choice-upload" i]'],
                      [/upload a cover you already have/i],
                      'Cover Choice (Upload)'
                    );
                    await new Promise((r) => setTimeout(r, 450));
                    attachFileViaDataTransfer(
                      ['#data-assets-cover-file-upload-AjaxInput', '#data-print-book-publisher-cover-file-upload-AjaxInput', 'input[type="file"][id*="cover" i]', 'input[type="file"][accept*="image"]', 'input[type="file"][accept*="pdf"]'],
                      covFile,
                      isPaperback ? 'Paperback PDF Cover Upload' : 'Cover Upload'
                    );
                  }
                }

                // AI-Generated Content disclosure (top-level Yes/No + granular Texts/Images/Translations dropdowns + tool name boxes)
                const aiText = b.aiDisclosure?.text || 'None';
                const aiImages = b.aiDisclosure?.images || 'None';
                const aiTranslations = b.aiDisclosure?.translations || 'None';
                const anyAi = aiText !== 'None' || aiImages !== 'None' || aiTranslations !== 'None';

                const aiSection = Array.from(document.querySelectorAll('section, div, fieldset')).find((el) =>
                  /did you use ai tools in creating/i.test(el.textContent || '') &&
                  el.querySelectorAll('input[type="radio"]').length >= 2 &&
                  (el.textContent || '').length < 2500
                );

                let aiRadioClicked = false;
                if (aiSection) {
                  const radios = Array.from(aiSection.querySelectorAll('input[type="radio"]'));
                  const target = radios.find((r) => (anyAi ? /true|yes/i : /false|no/i).test(r.value || r.id || '')) || radios[anyAi ? 0 : 1];
                  if (target) {
                    target.click();
                    target.checked = true;
                    target.dispatchEvent(new Event('change', { bubbles: true }));
                    filled.push(`AI-Generated Content (${anyAi ? 'Yes' : 'No'})`);
                    aiRadioClicked = true;
                  }
                }
                if (!aiRadioClicked) {
                  clickRadioOrCheckbox(
                    anyAi
                      ? ['input[type="radio"][name*="ai" i][value="true" i]', 'input[type="radio"][id*="ai-yes" i]', 'input[type="radio"][value="YES" i]']
                      : ['input[type="radio"][name*="ai" i][value="false" i]', 'input[type="radio"][id*="ai-no" i]', 'input[type="radio"][value="NO" i]'],
                    [],
                    `AI-Generated Content (${anyAi ? 'Yes' : 'No'})`
                  );
                }

                if (anyAi) {
                  await new Promise((r) => setTimeout(r, 400));
                  const aiRoot = aiSection || document;
                  const selects = Array.from(aiRoot.querySelectorAll('select'));

                  const pickDropdown = (selectSelectors, fallbackIndex, targetText, label) => {
                    let selectEl = null;
                    for (const sel of selectSelectors) {
                      const found = aiRoot.querySelector(sel);
                      if (found && found.tagName === 'SELECT') { selectEl = found; break; }
                    }
                    if (!selectEl && selects[fallbackIndex]) {
                      selectEl = selects[fallbackIndex];
                    }
                    if (!selectEl) return false;

                    const wanted = (targetText || 'None').toLowerCase();
                    const opts = Array.from(selectEl.options);
                    let opt = opts.find((o) => (o.textContent || '').toLowerCase().includes(wanted.slice(0, 18)));
                    if (!opt && /ai-generated|entire/i.test(wanted)) {
                      opt = opts.find((o) => /entire work.*extensive|one or a few.*extensive|minimal/i.test(o.textContent || ''));
                    }
                    if (!opt && /ai-assisted|some|few/i.test(wanted)) {
                      opt = opts.find((o) => /some sections.*extensive|one or a few.*extensive|some/i.test(o.textContent || ''));
                    }
                    if (!opt && wanted === 'none') {
                      opt = opts.find((o) => /^none$/i.test((o.textContent || '').trim()));
                    }
                    if (opt) {
                      selectEl.value = opt.value;
                      selectEl.dispatchEvent(new Event('input', { bubbles: true }));
                      selectEl.dispatchEvent(new Event('change', { bubbles: true }));
                      selectEl.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                      filled.push(`${label}: ${opt.textContent?.trim()}`);
                      return true;
                    }
                    return false;
                  };

                  pickDropdown(['select[name*="text" i][name*="ai" i]', 'select[id*="ai-text" i]'], 0, aiText, 'AI Texts');
                  pickDropdown(['select[name*="image" i][name*="ai" i]', 'select[id*="ai-image" i]'], 1, aiImages, 'AI Images');
                  pickDropdown(['select[name*="translat" i][name*="ai" i]', 'select[id*="ai-translat" i]'], 2, aiTranslations, 'AI Translations');

                  // Wait for KDP to reveal "Which tool(s) did you use..." text inputs and fill the first box of each
                  await new Promise((r) => setTimeout(r, 400));
                  const toolPrompts = Array.from(aiRoot.querySelectorAll('div, section, fieldset')).filter((el) =>
                    /which tool\(s\) did you use/i.test(el.textContent || '') &&
                    el.querySelectorAll('input[type="text"], input:not([type])').length >= 1 &&
                    (el.textContent || '').length < 400
                  );
                  for (const block of toolPrompts) {
                    const txt = (block.textContent || '').toLowerCase();
                    const firstBox = block.querySelector('input[type="text"], input:not([type])');
                    if (firstBox && !firstBox.value) {
                      const toolName = txt.includes('image') ? 'Gemini' : 'Multiple';
                      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set;
                      if (setter) setter.call(firstBox, toolName);
                      else firstBox.value = toolName;
                      firstBox.dispatchEvent(new Event('input', { bubbles: true }));
                      firstBox.dispatchEvent(new Event('change', { bubbles: true }));
                      firstBox.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                      filled.push(`AI Tool (${txt.includes('image') ? 'Images' : 'Texts'}: ${toolName})`);
                    }
                  }
                }

                // Accessibility Features: default to "None of the informative images include alternative text" for standard novels
                clickRadioOrCheckbox(
                  [],
                  [/none of the informative images include alternative text/i],
                  'Accessibility (No Informative Images)'
                );

                // Tick ALL post-upload confirmation checkboxes ("By clicking this, I confirm that my answers are accurate")
                // KDP renders one under AI-Generated Content AND a second one under Accessibility Features!
                await new Promise((r) => setTimeout(r, 350));
                let confirmCount = 0;
                const allCheckboxes = Array.from(document.querySelectorAll('input[type="checkbox"]'));
                for (const cb of allCheckboxes) {
                  const containerText = (cb.closest('label, div, section, fieldset')?.textContent || '');
                  if (/confirm that my answers are accurate|answers are accurate/i.test(containerText)) {
                    if (!cb.checked && !cb.disabled) {
                      cb.click();
                      cb.checked = true;
                      cb.dispatchEvent(new Event('change', { bubbles: true }));
                    }
                    confirmCount++;
                  }
                }
                if (confirmCount > 0) {
                  filled.push(`Accuracy Confirmations (${confirmCount})`);
                }

                // Report KDP Online Preview / Quality Check status if visible
                const qcMatch = (document.body?.innerText || '').match(/(Running quality check[^\n]*|We found \d+ possible spelling errors[^\n]*|No spelling errors found[^\n]*)/i);
                if (qcMatch) {
                  notes.push(`KDP Quality Check: ${qcMatch[1].trim()}`);
                }

                // ALWAYS default to Save as Draft on Content so uploads settle safely before user proceeds
                const savedContentDraft = clickSafeButton(/^save as draft$/i);
                if (savedContentDraft) notes.push(`Saved safely via "${savedContentDraft}" (draft default).`);
              }

              // === TAB 3: PRICING (HARD STOP BEFORE PUBLISH — ALWAYS SAVE AS DRAFT) ===
              const isPricing = /\/pricing/i.test(url) || Boolean(document.querySelector('input[name*="price" i], #save-and-publish-announce')) || /pricing,\s*royalty,\s*and\s*distribution/i.test(document.body?.innerText || '');
              if (isPricing) {
                // 1) KDP Select Enrollment checkbox
                const kdpSelectCb = Array.from(document.querySelectorAll('input[type="checkbox"]')).find((cb) =>
                  /enroll my book in kdp select/i.test(cb.closest('label, div, section')?.textContent || '')
                );
                if (kdpSelectCb && !kdpSelectCb.disabled) {
                  const wantSelect = Boolean(b.enrollKdpSelect);
                  if (kdpSelectCb.checked !== wantSelect) {
                    kdpSelectCb.click();
                    kdpSelectCb.checked = wantSelect;
                    kdpSelectCb.dispatchEvent(new Event('change', { bubbles: true }));
                  }
                  filled.push(`KDP Select (${wantSelect ? 'Enrolled' : 'Not Enrolled'})`);
                }

                // 2) Territories: All territories (worldwide rights)
                clickRadioOrCheckbox(
                  ['input[type="radio"][name*="territor" i][value*="WORLD" i]', 'input[id*="worldwide" i]'],
                  [/all territories/i],
                  'Territories (Worldwide)'
                );

                // 3) Royalty plan (70% vs 35%)
                const want35 = String(b.royaltyPlan || '70').includes('35');
                clickRadioOrCheckbox(
                  want35
                    ? ['input[type="radio"][name*="royalty" i][value*="35"]', 'input[id*="royalty-35" i]']
                    : ['input[type="radio"][name*="royalty" i][value*="70"]', 'input[id*="royalty-70" i]'],
                  want35 ? [/^35%$/i] : [/^70%$/i],
                  `Royalty (${want35 ? '35%' : '70%'})`
                );
                await new Promise((r) => setTimeout(r, 350));

                // 4) Fill primary marketplace price + auto-populate ALL 12 international marketplaces
                if (b.listPriceGbp) {
                  const primaryMpSelect = document.querySelector('select[name*="marketplace" i], select[id*="marketplace" i]');
                  const primaryMpText = (primaryMpSelect?.options?.[primaryMpSelect.selectedIndex]?.textContent || '').toLowerCase();
                  const isUsPrimary = primaryMpText.includes('amazon.com') && !primaryMpText.includes('.co.uk');
                  const basePrice = isUsPrimary
                    ? (Math.max(2.99, Math.round(Number(b.listPriceGbp) * 1.28) - 0.01)).toFixed(2)
                    : Number(b.listPriceGbp).toFixed(2);

                  // Find the deepest/smallest primary table row containing "Base all marketplaces on this price" or Amazon.co.uk
                  const trRows = Array.from(document.querySelectorAll('tr'));
                  const findPriceInputInRow = (row) =>
                    row ? row.querySelector('input[type="text"], input[type="number"], input:not([type]):not([disabled])') : null;

                  let targetPriceInput = null;
                  const primaryRow = trRows.find((r) => /base all marketplaces on this price/i.test(r.textContent || '') && findPriceInputInRow(r));
                  if (primaryRow) {
                    targetPriceInput = findPriceInputInRow(primaryRow);
                  }
                  if (!targetPriceInput) {
                    const preferredNeedle = isUsPrimary ? /amazon\.com(?!\.)/i : /amazon\.co\.uk/i;
                    const mpRow = trRows.find((r) => preferredNeedle.test(r.textContent || '') && findPriceInputInRow(r));
                    if (mpRow) targetPriceInput = findPriceInputInRow(mpRow);
                  }

                  if (targetPriceInput) {
                    targetPriceInput.focus();
                    const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set;
                    if (setter) setter.call(targetPriceInput, basePrice);
                    else targetPriceInput.value = basePrice;
                    targetPriceInput.dispatchEvent(new Event('input', { bubbles: true }));
                    targetPriceInput.dispatchEvent(new Event('change', { bubbles: true }));
                    targetPriceInput.dispatchEvent(new FocusEvent('blur', { bubbles: true }));
                    filled.push(`Primary Price (${isUsPrimary ? '$' : '£'}${basePrice})`);
                  } else {
                    setInput(
                      ['input[name*="list_price" i]', 'input[id*="price-input" i]', 'input[aria-label*="List price" i]'],
                      basePrice,
                      `List Price (${basePrice})`,
                      [/list\s+price/i]
                    );
                  }

                  // Click "Base all marketplaces on this price" if present to auto-fill all 12 global stores
                  await new Promise((r) => setTimeout(r, 300));
                  const baseAllLink = Array.from(document.querySelectorAll('a, button, span[role="button"]')).find((el) =>
                    /base all marketplaces on this price/i.test(el.textContent || '')
                  );
                  if (baseAllLink) {
                    baseAllLink.click();
                    filled.push('Auto-Calculated All 12 Marketplaces');
                    await new Promise((r) => setTimeout(r, 400));
                  }
                }

                // 5) HARD STOP GUARD: ALWAYS click "Save as Draft" — NEVER click "Publish Your Kindle eBook"
                const savedPricingDraft = clickSafeButton(/^save as draft$/i);
                if (savedPricingDraft) {
                  await new Promise((r) => setTimeout(r, 1200));
                }
                const saveOk = /save successful/i.test(document.body?.innerText || '');
                const acctIncomplete = /account information incomplete/i.test(document.body?.innerText || '');
                if (saveOk) filled.push('Save Successful!');
                if (acctIncomplete) notes.push('KDP Note: Account Information Incomplete (finish 2SV/tax in KDP Account before final publish).');
                notes.push(savedPricingDraft
                  ? `HARD-STOP GUARD ACTIVE: Saved via "${savedPricingDraft}"${saveOk ? ' (Save Successful!)' : ''} — Final Publish button was NEVER clicked.`
                  : 'HARD-STOP GUARD ACTIVE: Final Publish button was NOT clicked. Review everything and click Save as Draft or Publish when ready.');
              }

              const domSample = filled.length === 0
                ? Array.from(document.querySelectorAll('input, textarea, select, iframe'))
                    .slice(0, 30)
                    .map((el) => `${el.tagName.toLowerCase()}#${el.id || ''}[name=${el.getAttribute('name') || ''}][type=${el.getAttribute('type') || ''}]`)
                    .join(', ')
                : '';

              return {
                ok: true,
                filled,
                notes,
                url,
                domSample,
              };
            },
          });

          const filledList = (fillRes && Array.isArray(fillRes.filled)) ? fillRes.filled : [];
          const noteStr = (fillRes && Array.isArray(fillRes.notes) && fillRes.notes.length > 0) ? ` ${fillRes.notes.join(' ')}` : '';
          result = {
            ok: true,
            reply: filledList.length > 0
              ? `Filled ${filledList.length} KDP control(s) in your existing Chrome tab (${filledList.join(', ')}).${noteStr}`
              : `No KDP boxes matched on ${fillRes?.url || 'current tab'}. Live DOM controls seen: ${fillRes?.domSample || 'none'}`,
          };
        }
      } else if (job.action === 'kdp-inspect-dom') {
        const tab = await getOrOpenTabInCurrentWindow('https://kdp.amazon.com', 'https://kdp.amazon.com/en_US/bookshelf');
        const [{ result: domInfo }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          func: () => {
            const inputs = Array.from(document.querySelectorAll('input, textarea, select')).slice(0, 40).map((el) => el.id || el.name || el.tagName);
            return {
              ok: true,
              reply: `Inspected your live KDP tab (${window.location.href.split('?')[0]}): found ${inputs.length} form controls.`,
            };
          },
        });
        result = domInfo || { ok: false, error: 'Could not inspect KDP tab.' };
      } else if (job.action === 'kdp-capture-sales') {
        const tab = await getOrOpenTabInCurrentWindow('https://kdpreports.amazon.com', 'https://kdpreports.amazon.com/dashboard');
        const [{ result: scraped }] = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          func: () => {
            const url = window.location.href.split('?')[0];
            if (url.includes('ap/signin') || url.includes('ap/mfa')) {
              return { ok: false, error: 'Please sign into Amazon KDP Reports in Chrome, then click Capture again.' };
            }
            const bodyText = (document.body?.innerText || '').replace(/\r/g, '').trim();
            return { ok: true, reply: bodyText.slice(0, 12000) };
          },
        });
        result = scraped || { ok: false, error: 'Could not read KDP Reports dashboard.' };
      }
    } catch (err) {
      result = { ok: false, error: String(err && err.message ? err.message : err) };
    }

    await postJson(`/api/extension/jobs/${job.id}`, result);
  } catch {
    // Ignore transient host offline errors.
  } finally {
    busy = false;
  }
}

// Keep MV3 service worker awake reliably via chrome.alarms + active poll
function ensureAlarm() {
  try {
    chrome.alarms.create('dtw-bridge-keepalive', { periodInMinutes: 0.5 });
  } catch { /* ignore */ }
}

chrome.alarms.onAlarm.addListener(() => {
  void sendHeartbeat();
  void processNextJob();
});

setInterval(() => {
  void sendHeartbeat();
  void processNextJob();
}, 1800);

chrome.runtime.onInstalled.addListener(() => {
  ensureAlarm();
  void sendHeartbeat();
});

chrome.runtime.onStartup.addListener(() => {
  ensureAlarm();
  void sendHeartbeat();
});

ensureAlarm();
void sendHeartbeat();
