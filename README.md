# DTW Book Publisher for Amazon KDP

A local desktop companion app for independent authors to edit self-written manuscripts, design covers, and automate Amazon Kindle Direct Publishing (KDP) uploads reliably — eliminating £250/book third-party upload fees while keeping full human authorship.

## Non-Negotiable Safety & Hygiene Guardrails

1. **STRICT PUBLIC REPO HYGIENE:** This repository is **PUBLIC**.
   **NEVER** commit Amazon KDP session URLs containing `?token=...`, cookies, Playwright `storageState.json`, `user-data-dir` / browser profiles, API keys, author personal or tax details, manuscripts, covers, or Amazon customer/account IDs.
2. **HARD STOP GUARD (`StopBeforePublish = true` / `DryRun = true`):**
   Amazon KDP has **no sandbox environment**. Automated test runs and the default pipeline **ALWAYS** stop at **"Save as Draft"** and refuse to click the final Publish button (`KdpPublishGuardException`).
3. **Human Authorship Boundary:**
   The author writes their own prose. Built-in editorial continuity checks, inline rewrite suggestions, and cover-art prompting are strictly advisory/asset-support only.

## Tech Stack (Law 39: Native C#/.NET First)

- **Backend & Orchestrator:** C# / .NET 9.0 (`DtwBookPublisher.Core`, `DtwBookPublisher.Host`)
- **Browser Automation:** `Microsoft.Playwright` (.NET) with persistent local browser profile (`user-data-dir` stored outside this repository)
- **Desktop Frontend:** Lightweight React + TypeScript + Vite (`ui/`)

## Repository Layout

```text
├── docs/
│   ├── ARCHITECTURE.md         # System design, data contract & Phase 1/v1 scope verdict
│   ├── KDP_DOM_MAP.md          # Phase 1 live KDP selector map (template pending recon)
│   └── BookProject.example.json
├── src/
│   ├── DtwBookPublisher.Core/  # BookProject models, KdpAutomationService, Hard-Stop Guard
│   └── DtwBookPublisher.Host/  # Loopback-only ASP.NET Core local host + REST API
├── tests/
│   └── DtwBookPublisher.Tests/ # Guardrail, selector, profile-hygiene & serialization tests
├── ui/                         # React + TypeScript + Vite desktop UI (dark mode default)
├── DTWBookPublisher.slnx
└── README.md
```

## Quickstart (Local Verification & Packaging)

```powershell
# 1. Restore, build, and run .NET unit tests (includes Hard-Stop Guard verification)
dotnet test DTWBookPublisher.slnx

# 2. Install UI dependencies, typecheck, and build React desktop UI
npm.cmd --prefix ui install
npm.cmd --prefix ui run typecheck
npm.cmd --prefix ui run build

# 3. Build self-contained Windows desktop installer (Serenity standard -> D:\MA-Updates)
powershell -ExecutionPolicy Bypass -File Installer\build-installer-inno.ps1
```

> **Note:** Phase 1 live KDP DOM reconnaissance has **not** yet been populated in [`docs/KDP_DOM_MAP.md`](docs/KDP_DOM_MAP.md). `KdpAutomationService` intentionally blocks browser automation runs until verified live selectors replace `[NEEDS_LIVE_RECON]` placeholders.
