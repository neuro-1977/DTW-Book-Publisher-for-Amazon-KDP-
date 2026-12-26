# SERENITY ↔ DTW BOOK PUBLISHER — BILATERAL ARCHITECTURE EXCHANGE
**Status:** Active Fleet Synergy (Captain-Ordered — Law 35)  
**Scope:** Proven, battle-tested architectural patterns shared both ways between **Mostly Armless (Serenity / Rev's Desk)** and **DTW Book Publisher (`v0.8.0+`)**. Zero internal MA bibles or private secrets — pure engineering architecture.

---

## 1. What Serenity / MA-Dev Contributes to DTW Book Publisher

DTW Book Publisher (`1bb9bbb`) already has an impressive foundation (`ManuscriptService`, `ManuscriptAnalyzerService`, `BrowserExtensionBridgeService`, `GeminiPartnerService`, `KdpAutomationService`, `KdpSalesService`, Chapter Studio, Cast & Continuity). Here are the **4 battle-tested Serenity patterns** to harden it into a complete, zero-friction end-to-end writing & publishing assistant for Auntie DTW:

### A. Non-Destructive Revision Snapshots (Adapted from `RevAutonomousLibraryService`)
* **Problem:** Elderly authors fear losing hours of writing if they click the wrong button or accept an editorial tweak.
* **Serenity Pattern:** Never overwrite a chapter or project in-place without archiving the prior state.
* **Concrete Upgrade for `ProjectStore.cs`:**
  * Before every chapter edit save, auto-fill apply, or editorial pass, append an immutable revision snapshot (`revisions/{projectId}/{timestamp}_{chapterId}.json`) with a short human label (`"Before Chapter 3 Continuity Pass"`).
  * Expose a 1-click **"Undo / Restore Earlier Draft"** button right inside Chapter Studio.

### B. Local Deterministic Continuity Pre-Check (Adapted from `RevAutonomousLibraryService.EditorialQa`)
* **Problem:** Free browser LLM turns (Gemini/ChatGPT) are rate-limited and slow if used for mechanical checks.
* **Serenity Pattern:** Run deterministic C# checks *locally* (<50 ms) against the **Cast & Continuity** ledger before sending a chapter to the browser partner:
  * Character name spelling drift (e.g., `"Eleanor"` vs `"Elenor"` via Levenshtein distance ≤ 2).
  * Dead/departed character reappearing in a later chapter without a flashback marker.
  * Missing/duplicate chapter numbers, empty chapters, or stray formatting artifacts (`###`, `[TODO]`, double spaces).
  * Reserve the browser Gemini partner for high-value creative/structural advice, blurbs, keywords, and cover prompts.

### C. Resilient KDP & Browser Bridge Receipts (Adapted from `NotebookLmAutomationService` + MA Browser Authority)
* **Serenity Pattern:** Modern SPAs (Amazon KDP, Gemini) shift CSS classes frequently.
  * Prefer semantic ARIA locators (`getByRole`, `getByLabel`, `placeholder`) over generated CSS classes in `KdpDomSelectors.cs`.
  * When any KDP step fails or times out, capture an exact structured receipt (URL, step name, missing locator, visible status banner text) instead of failing silently.
  * Keep **Logged-In System Chrome** (`BrowserExtensionBridgeService` / CDP attach) as the **only default path** — never surprise the user by popping open a blank unauthenticated Chromium window.
  * Keep `KdpPublishGuardException` (`StopBeforePublish = true`) permanently enforced in test mode so Captain can run full end-to-end tests with real reference books up to `Save as Draft` / pre-Publish review.

### D. "Simple Mode" 3-Step Guided Wizard for Auntie DTW
* Keep the full Dark-Mode Editorial Studio available under **"Full Studio"**, while offering a default calm, large-font (`15px–18px` readable text) **3-Step Guided View** for Auntie DTW:
  1. **Step 1 — Drop Your Book:** Drag-and-drop `.docx` / `.pdf` / `.rtf` / `.odt` / `.epub`. App automatically extracts title, chapters, cast, blurb, 7 keywords, categories, and cover ideas.
  2. **Step 2 — Check My Suggestions:** Simple checklist of plain-English cards (*"Title: ... [Looks Good] [Change]"*, *"Back-Cover Blurb: ... [Looks Good] [Rewrite]"*, *"Cover Art: [Preview / Generate]"*). Only flag boxes that truly need her input (e.g., Price, Paperback vs. eBook).
  3. **Step 3 — Fill Amazon KDP:** One button (*"Fill Everything on Amazon KDP"*) drives her already-logged-in Chrome tab across Details → Content → Pricing and stops right at the final **Publish** button with a calm message: *"Everything is filled in and checked. Have a final look and click Publish whenever you're ready."*

---

## 2. What DTW Book Publisher Contributes BACK to Serenity / MA-Dev

Per Captain's directive (*"learn both ways, where we can help it, and where it can help us internally"*), these proven DTW innovations are flagged as **upstream upgrades for Mostly Armless (Rev's Desk & MA Writing Assistant)**:

1. **Multi-Format Pure C# Manuscript Importer & Layout-Aware PDF Scanner (`ManuscriptService.cs`):**
   * DTW's `.docx` / `.pdf` / `.epub` / `.odt` / `.rtf` / `.html` importer + layout-aware PDF paragraph scanner + metadata scrubber is pure C#/.NET (Law 39 compliant!) and should be ported into MA-Dev's **Rev's Desk** and **MA Writing Assistant** so Serenity can ingest reference books cleanly.
2. **Per-Chapter Studio & Cast/Continuity Auto-Fill:**
   * Rev's Desk currently edits an entire 18-chapter novel in one flat textarea. Porting DTW's automatic chapter slicing, per-chapter editor, and live **Cast & Continuity** sidebar directly strengthens Rev's Desk and Serenity's internal publishing pipeline.
3. **Export-Ready Book Packaging (Clean `.docx` / `.epub` + KDP Readiness Checklist):**
   * DTW's export metadata scrubber and KDP readiness checks give Serenity's Bookshelf a clean path from internal novel → clean shareable book artifact.
4. **Zero-Friction Logged-In Chrome Bridge (`BrowserExtensionBridgeService.cs`):**
   * Cross-pollinate any hardened Chrome tab-reuse / extension-bridge lessons with Serenity's Browser Authority.

---

## 3. End-to-End Completion Target
* Complete the **Simple Mode 3-Step Guided Wizard**, **Non-Destructive Revision Snapshots**, **Local Continuity Pre-Check**, and **100% Logged-In Chrome Bridge** flow.
* Verify end-to-end against Captain's real reference books up to KDP `Save as Draft` / pre-Publish stop (zero accidental publish).
* Deliver via full **C.P.R. + S.U.R.E.** (`D:\MA-Updates\DTWBookPublisher-Setup-latest.exe` + live runtime receipt).
