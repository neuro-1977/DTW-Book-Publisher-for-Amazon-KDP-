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
      .filter((t) => typeof t.url === 'string' && (t.url.startsWith('https://gemini.google.com') || t.url.startsWith('https://kdp.amazon.com')))
      .map((t) => ({
        id: t.id || 0,
        title: t.title || '',
        url: (t.url || '').split('?')[0],
        active: Boolean(t.active),
      }));

    await postJson('/api/extension/heartbeat', {
      version: '0.8.0',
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
          el.value = text;
          el.dispatchEvent(new Event('input', { bubbles: true }));
        } else {
          el.textContent = text;
          el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));
        }
      }

      function clickSend() {
        const btn =
          document.querySelector('button[aria-label*="Send" i]') ||
          document.querySelector('button[data-testid="send-button"]') ||
          document.querySelector('button.send-button');
        if (btn && !btn.disabled) {
          btn.click();
          return true;
        }
        return false;
      }

      function getResponses() {
        return Array.from(document.querySelectorAll('message-content, .model-response-text, model-response'));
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

      const priorCount = getResponses().length;
      const priorImgCount = getGeneratedImages().length;

      if (prompt) {
        setComposerText(composer, prompt);
        await sleep(300);
      }

      if (mode === 'gemini-prefill') {
        return { ok: true, prefilled: true, reply: '' };
      }

      if (!clickSend()) {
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

      // gemini-ask: wait for stable reply text
      const deadline = Date.now() + 75000;
      let lastText = '';
      let stableSince = 0;
      while (Date.now() < deadline) {
        await sleep(700);
        const resps = getResponses();
        if (resps.length <= priorCount) continue;
        const latest = (resps[resps.length - 1].innerText || '').trim();
        if (latest.length < 30) continue;
        const stopBtn = document.querySelector('button[aria-label*="Stop" i]');
        const generating = stopBtn && stopBtn.offsetParent !== null;
        if (latest === lastText && !generating) {
          if (!stableSince) stableSince = Date.now();
          if (Date.now() - stableSince >= 2200) {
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

async function processNextJob() {
  if (busy) return;
  busy = true;
  try {
    const job = await getJson('/api/extension/next');
    if (!job || !job.id) return;

    let result = { ok: false, error: 'Unsupported job action.' };
    try {
      if (job.action === 'gemini-ask' || job.action === 'gemini-prefill' || job.action === 'gemini-generate-cover' || job.action === 'gemini-capture-existing-cover') {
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

setInterval(() => {
  void sendHeartbeat();
  void processNextJob();
}, 1800);

chrome.runtime.onInstalled.addListener(() => {
  void sendHeartbeat();
});

void sendHeartbeat();
