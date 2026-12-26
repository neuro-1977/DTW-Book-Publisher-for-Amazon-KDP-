# DTW Book Publisher — Architecture & Engineering Verdict

**Status:** Active Local Desktop Application (C#/.NET 9.0 + WebView2 + Playwright + React)  
**Target User:** Independent authors (Single-click local desktop publisher)  
**Safety Mode:** `StopBeforePublish = true`, `DryRun = true` (Hard-Stop at *Save as Draft*)

---

## 1. Architectural Verdict

1. **Stack Confirmed (Law 39 Compliant):**
   - **C# / .NET 9.0** owns the local host, project storage, pipeline state machine, and safety interlocks (`DtwBookPublisher.Core` + `DtwBookPublisher.Host`).
   - **Microsoft.Playwright (.NET)** drives Chromium deterministically against live KDP pages using a persistent local `user-data-dir` (outside the Git checkout).
   - **React + TypeScript + Vite** provides a calm, dark-mode-by-default desktop UI with clear 3-step publishing status and a collapsible Playwright execution log.
2. **Standalone App vs. Mostly Armless IDE Surface:**
   - **Verdict:** Build and ship as a **standalone, decoupled desktop/local-host application** (`D:\_Code_\DTW-Book-Publisher-for-Amazon-KDP-`) that registers cleanly in Mostly Armless Source Control for development oversight, rather than embedding into `MA-Dev`.
   - **Why:** The author needs a simple, zero-clutter installer on their own PC with zero dependency on Serenity's internal PostgreSQL brain or developer IDE.
3. **Target v1 Scope vs. Phase 2:**
   - **v1 Scope (Now):** Deterministic KDP Uploader + My Books local project store (Bookshelf → Tab 1 Details & AI Disclosure → Tab 2 Content/Manuscript/Cover → Tab 3 Pricing → **Save as Draft** hard-stop).
   - **Phase 2 Scope (Deferred):** Integrated Writing Surface and optional free browser-tab LLM bridge (or local Qwen 9B seam) for read-only chapter continuity checks and cover-art prompting.

---

## 2. System Topology

```text
[ DTW Book Publisher Desktop UI (React / TypeScript / Vite in WebView2) ]
        │
        ▼  (Loopback HTTP: http://127.0.0.1:5215/api/*)
[ DTW Local Host (ASP.NET Core / .NET 9.0) ]
        │
        ├── ProjectStore (%LOCALAPPDATA%\DtwBookPublisher\projects\)
        │     └── Stores BookProject JSON outside any Git working tree
        │
        ├── Pipeline State Machine
        │     └── Draft -> AssetsReady -> DetailsFilled -> ContentUploaded
        │         -> PricingConfigured -> SavedAsDraft | BlockedAtPublishGuard
        │
        └── KdpAutomationService (Microsoft.Playwright .NET)
              ├── Persistent Browser Context (%LOCALAPPDATA%\DtwBookPublisher\browser-profile)
              ├── Auth Guard (halts cleanly if redirected to ap/signin)
              ├── Selector Guard (refuses [NEEDS_LIVE_RECON] placeholders)
              └── Hard-Stop Guard (StopBeforePublish = true; NEVER clicks Publish)
```

---

## 3. Core Data Contract (`BookProject`)

See [`docs/BookProject.example.json`](BookProject.example.json) for the sanitized reference payload:
- `projectId`: GUID string
- `format`: `"ebook"` | `"paperback"`
- `metadata`: `title`, `subtitle`, `authorFirstName`, `authorLastName`, `descriptionHtml`, `keywords` (up to 7), `categories`, `adultContent`, `aiDisclosure` (`text`, `images`, `translations` — explicitly modeled to satisfy KDP's mandatory AI-generated content declaration)
- `assets`: `manuscriptPath`, `coverPath`
- `pricing`: `marketplace` (default `"amazon.co.uk"`), `royaltyPlan` (`"35"` | `"70"`), `listPriceGbp`
- `automation`: `stopBeforePublish` (default `true`), `dryRun` (default `true`)

---

## 4. Non-Negotiable Safety Interlocks

### A. KDP Hard-Stop Guard (`KdpPublishGuardException`)
Amazon KDP provides **no sandbox**. Every automated pipeline run enforces:
1. `AutomationGuardOptions.StopBeforePublish` defaults to `true` and `DryRun` defaults to `true`.
2. `KdpAutomationService.AssertPublishBlocked(options)` explicitly throws `KdpPublishGuardException` if any code path attempts to invoke the Publish step while either `StopBeforePublish` or `DryRun` is `true`.
3. Even in `v1` automated test mode, the terminal Playwright action is **Save as Draft**.

### B. Persistent Browser Profile & Repo Isolation
1. `KdpAutomationService` validates the supplied `userDataDir` before launching Chromium: if the target folder is located inside a `.git` repository working tree, it immediately throws `KdpPublishGuardException` to prevent accidental profile/cookie commits.
2. Live `?token=...` URLs, cookies, `storageState.json`, and Amazon customer IDs are strictly forbidden in repository files, logs committed to Git, and documentation.
