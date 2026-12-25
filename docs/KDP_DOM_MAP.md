# Amazon KDP Live DOM Selector Map (Phase 1 Recon Template)

> **STRICT SANITIZATION RULE:**  
> When recording live selectors from Amazon KDP, **NEVER** paste URLs with `?token=...`, session cookies, Amazon `customerId` values, book titles belonging to private manuscripts, or personal account identifiers into this file. Record **DOM selectors, element tags/attributes, iframe boundaries, and state transitions only**.

**Recon Status:** `PENDING_PHASE_1` — All `[NEEDS_LIVE_RECON]` entries must be inspected on the live authenticated KDP session before `KdpDomSelectors.RequireVerifiedSelectors()` will permit Playwright execution.

---

## 0. Authentication & Session Guard

| Check | Expected / Observed | Selector / URL Rule | Status |
| :--- | :--- | :--- | :--- |
| Bookshelf Base URL | `https://kdp.amazon.com/en_US/bookshelf` | Strip any `?token=...` query string before logging | `[VERIFIED_CONVENTION]` |
| Sign-in Redirect Guard | URL contains `ap/signin` or `ap/mfa` | Halt automation and prompt Captain/DTW to sign in interactively | `[NEEDS_LIVE_RECON]` |
| Authenticated Marker | Bookshelf header / `+ Create` button visible | `[NEEDS_LIVE_RECON]` | `[NEEDS_LIVE_RECON]` |

---

## 1. Bookshelf Entry (`+ Create`)

| Element | Purpose | Selector | Notes / Iframe | Status |
| :--- | :--- | :--- | :--- | :--- |
| Create Title Button | Opens format picker (`+ Create`) | `[NEEDS_LIVE_RECON]` | — | `[NEEDS_LIVE_RECON]` |
| Create eBook Action | Starts new Kindle eBook draft | `[NEEDS_LIVE_RECON]` | — | `[NEEDS_LIVE_RECON]` |
| Create Paperback Action | Starts new Paperback draft | `[NEEDS_LIVE_RECON]` | — | `[NEEDS_LIVE_RECON]` |

---

## 2. Tab 1 — Book Details

| Field | Control Type | Selector | Notes | Status |
| :--- | :--- | :--- | :--- | :--- |
| Language | `<select>` / dropdown | `[NEEDS_LIVE_RECON]` | e.g., English | `[NEEDS_LIVE_RECON]` |
| Book Title | `<input type="text">` | `[NEEDS_LIVE_RECON]` | Required | `[NEEDS_LIVE_RECON]` |
| Subtitle | `<input type="text">` | `[NEEDS_LIVE_RECON]` | Optional | `[NEEDS_LIVE_RECON]` |
| Series | Modal / link | `[NEEDS_LIVE_RECON]` | Optional | `[NEEDS_LIVE_RECON]` |
| Author First Name | `<input type="text">` | `[NEEDS_LIVE_RECON]` | Required | `[NEEDS_LIVE_RECON]` |
| Author Last Name | `<input type="text">` | `[NEEDS_LIVE_RECON]` | Required | `[NEEDS_LIVE_RECON]` |
| Description | Rich text editor / iframe | `[NEEDS_LIVE_RECON]` | Check iframe / `contenteditable` | `[NEEDS_LIVE_RECON]` |
| Publishing Rights | Radio group | `[NEEDS_LIVE_RECON]` | Own copyright vs public domain | `[NEEDS_LIVE_RECON]` |
| Primary Audience / Adult Content | Radio group (`Yes`/`No`) | `[NEEDS_LIVE_RECON]` | Required | `[NEEDS_LIVE_RECON]` |
| Keywords (Slots 1–7) | 7x `<input type="text">` | `[NEEDS_LIVE_RECON]` | Indexed or name-pattern | `[NEEDS_LIVE_RECON]` |
| Categories Modal | Trigger + checkbox tree | `[NEEDS_LIVE_RECON]` | Marketplace + max 3 categories | `[NEEDS_LIVE_RECON]` |
| Release Options | Radio group | `[NEEDS_LIVE_RECON]` | Ready to release now vs pre-order | `[NEEDS_LIVE_RECON]` |
| Save and Continue | Primary `<button>` | `[NEEDS_LIVE_RECON]` | Advances to Tab 2 | `[NEEDS_LIVE_RECON]` |

---

## 3. Tab 2 — Content

| Field | Control Type | Selector | Notes | Status |
| :--- | :--- | :--- | :--- | :--- |
| DRM Toggle | Radio group (`Yes`/`No`) | `[NEEDS_LIVE_RECON]` | eBook only | `[NEEDS_LIVE_RECON]` |
| Manuscript Upload | `<input type="file">` | `[NEEDS_LIVE_RECON]` | Use `SetInputFilesAsync` | `[NEEDS_LIVE_RECON]` |
| Manuscript Processing Status | Status banner / spinner | `[NEEDS_LIVE_RECON]` | Wait until conversion succeeds | `[NEEDS_LIVE_RECON]` |
| Cover Option Radio | Upload own vs Cover Creator | `[NEEDS_LIVE_RECON]` | Select upload-own | `[NEEDS_LIVE_RECON]` |
| Cover File Upload | `<input type="file">` | `[NEEDS_LIVE_RECON]` | Use `SetInputFilesAsync` | `[NEEDS_LIVE_RECON]` |
| AI-Generated Content Disclosure | Radio group (`Yes`/`No`) | `[NEEDS_LIVE_RECON]` | Mandatory KDP compliance section | `[NEEDS_LIVE_RECON]` |
| AI Text / Images / Translations | Sub-radios / selects | `[NEEDS_LIVE_RECON]` | Appears if `Yes` selected | `[NEEDS_LIVE_RECON]` |
| Kindle eBook Previewer | Status indicator | `[NEEDS_LIVE_RECON]` | Verify no blocking errors | `[NEEDS_LIVE_RECON]` |
| Save and Continue | Primary `<button>` | `[NEEDS_LIVE_RECON]` | Advances to Tab 3 | `[NEEDS_LIVE_RECON]` |

---

## 4. Tab 3 — Pricing & Safe Terminus

| Field | Control Type | Selector | Notes | Status |
| :--- | :--- | :--- | :--- | :--- |
| KDP Select Enrollment | Checkbox / opt-in | `[NEEDS_LIVE_RECON]` | Optional | `[NEEDS_LIVE_RECON]` |
| Territories | Radio (`All` / `Individual`) | `[NEEDS_LIVE_RECON]` | Usually All territories | `[NEEDS_LIVE_RECON]` |
| Primary Marketplace | `<select>` | `[NEEDS_LIVE_RECON]` | e.g., `Amazon.co.uk` | `[NEEDS_LIVE_RECON]` |
| Royalty Plan | Radio (`35%` / `70%`) | `[NEEDS_LIVE_RECON]` | Verify price band eligibility | `[NEEDS_LIVE_RECON]` |
| List Price Input | `<input type="text">` | `[NEEDS_LIVE_RECON]` | Primary marketplace price | `[NEEDS_LIVE_RECON]` |
| **Save as Draft** *(SAFE TERMINUS)* | Secondary `<button>` | `[NEEDS_LIVE_RECON]` | **Always stop here when `StopBeforePublish = true`** | `[NEEDS_LIVE_RECON]` |
| **Publish Button** *(HARD-STOP BOUNDARY)* | Primary `<button>` | `[NEEDS_LIVE_RECON]` | **NEVER CLICKED in automated test mode** | `[NEEDS_LIVE_RECON]` |
