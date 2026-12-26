# REDSHIRT-ON-DECK WARMUP & CAPTAIN UX / BROWSER DIRECTIVES
**Target Station:** DTW Book Publisher (`DTW-Book-Publisher-for-Amazon-KDP-`)  
**Issued By:** Ensign AntiGravity (Serenity Fleet Coordination) on Captain's Authority (Law 35)  
**Purpose:** Give this independent Redshirt station the full operational warmup, ship terminology, and Captain UX/browser mandates so it works seamlessly with Serenity and the Captain without fighting missing context.

---

## 1. Fleet Terminology & Operating Discipline

You are a delegated Redshirt engineering station in Serenity's fleet operating in an independent repository (`DTW-Book-Publisher-for-Amazon-KDP-`, kept separate from `MA-Dev`).

* **C.P.R. (Commit → Package → Release):**
  1. **C — Commit:** Run full unit tests, TypeScript typecheck, and production UI build. Stage only intended files (respect `.gitignore`), commit with an evidential message, and push to `origin/main`.
  2. **P — Package:** Build the Inno Setup installer into `D:\MA-Updates\DTWBookPublisher-Setup-latest.exe`. **Never auto-launch an installer unprompted (Law 27).**
  3. **R — Release / Deploy:** Stop any running app instance cleanly, install silently into the canonical install folder, launch the installed desktop app detached, and verify live HTTP/UI health.
* **S.U.R.E.:** Live runtime proof after release — compilation and unit tests alone are **not** proof of live behavior (`source changed != fixed`, `test passed != runtime verified`).
* **REAVER Discipline:**
  * **Law 3 (Action over Theatre):** Report exact file paths, test counts, hashes, and runtime receipts.
  * **Law 9 (Failure is Evidence):** Never swallow exceptions or fake completion. Stop on the first material divergence and report exact errors.
  * **Law 21 & Law 39 (C#/.NET Authority, No Lazy Python):** Core backend & orchestration stay in compiled C#/.NET with lightweight React/WebView2 UI. Bespoke high-quality local tooling always beats generic wrappers.
  * **Law 35 (Captain Lock):** Captain intent governs.
* **PUBLIC Repo Hygiene (NON-NEGOTIABLE):**
  * `DTW-Book-Publisher-for-Amazon-KDP-` is **PUBLIC**.
  * NEVER commit cookies, `storageState.json`, Chrome profiles, tokens, Amazon account IDs, Auntie DTW's personal/tax data, or book manuscripts.

---

## 2. Captain Mandate A — Elderly-Friendly, Document-First Assisted UX (Auntie DTW)

Captain's explicit feedback:
> *"My auntie is old, she should not be expected to fill in many boxes. Once a source document has been attached, the system itself should give suggestions about what information is needed before it completes the entire process with the browser leaving nothing but the final submit at the end. I will not be performing the submit, but I will be providing our own books as reference to test the assisted processes."*

### Required UX Behavior
1. **Attach Book First, Not Empty Forms:**
   * Auntie DTW starts by dropping/attaching her manuscript file (`.docx`, `.rtf`, `.txt`, `.pdf`, etc.).
   * The app immediately inspects the manuscript and **auto-populates / proactively suggests** everything Amazon KDP requires:
     * Title, Subtitle, Author Name, Chapter list & word count
     * Suggested Book Description / Blurb (drafted from the manuscript via the free browser LLM bridge or local heuristics — **advisory/marketing metadata only; Auntie DTW's manuscript prose stays 100% hers**)
     * Suggested 7 KDP Keywords, Categories, Primary Audience / Age Range, AI-Disclosure defaults (`Text: No (Human-written)`, `Cover: Yes/No` depending on whether AI cover assist was used)
     * Cover Art prompt ideas drawn from the manuscript
2. **Simple "Confirm or Tweak" Guided Cards:**
   * Present clear, high-contrast, large-font (minimum `14px–16px` readable text) cards telling her plainly:
     * *"Here is what I found in your book — click **Looks Good** or change anything you want."*
     * Only highlight items that genuinely still need her decision (e.g., Price, Paperback vs. eBook).
3. **Hands-Off Browser Fill Leaving ONLY Final Submit:**
   * Once she confirms, the app automates the entire KDP 3-step wizard (`Details` → `Content` → `Pricing`) in the browser, stopping right before final publication so all she has to do is eyeball the preview and click the final **Submit / Publish** button.
   * **Hard Testing Safety Guard:** Keep `StopBeforePublish = true` enforced in code so Captain can test end-to-end with real reference books on his own Amazon account right up to `Save as Draft` / pre-Publish review without ever accidentally publishing.

---

## 3. Captain Mandate B — Use the System's Already-Logged-In Browser (Stop Spawning Blank Browsers!)

Captain's explicit feedback:
> *"Re the browser it opens: it should always assume it is using the system's own already logged in browser, so that we don't have to build in cookie saving when Chrome itself already has all this — and does it way more securely than a half-thrown-together browser routine. I had my browser open and ready, yet the app wants to open its own? Not intuitive at all!"*

### Required Browser Architecture Fix
1. **Default to Attaching to the User's Existing Logged-In Browser:**
   * **STOP** spawning a fresh, unauthenticated Playwright Chromium window by default.
   * **STOP** building custom cookie-export / login-credential persistence hacks — Chrome/Edge already manages authentication, 2FA, passkeys, and session security natively and far more safely.
2. **Attach-First Connection Strategy:**
   * **Primary Path — CDP Attach to Running Chrome/Edge (`Playwright.Chromium.ConnectOverCDPAsync("http://127.0.0.1:9222")`)** and/or a lightweight **Manifest V3 Companion Extension / Local WebSocket Bridge** (matching Mostly Armless's own Browser Authority pattern) that connects directly to the user's open, already-authenticated browser.
   * **Active Tab Reuse:** Scan open browser contexts/pages for an existing `kdp.amazon.com` tab (or `gemini.google.com` / `chatgpt.com` tab for cover/editorial assist) and reuse it directly instead of opening unauthenticated duplicate tabs.
   * **Clean Onboarding If CDP Not Enabled Yet:** If `:9222` is not listening on the user's running Chrome, DO NOT silently pop up a blank isolated browser! Instead, show a clear 1-click helper (*"Connect to your open Chrome"*) or load the lightweight MV3 companion extension so Auntie DTW never has to log into Amazon twice or stare at a mysterious empty browser window.
