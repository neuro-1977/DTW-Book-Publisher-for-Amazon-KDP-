import { useEffect, useMemo, useState } from 'react';

interface AiDisclosureSettings {
  text: string;
  images: string;
  translations: string;
}

interface BookMetadata {
  language: string;
  title: string;
  subtitle: string;
  authorFirstName: string;
  authorLastName: string;
  descriptionHtml: string;
  keywords: string[];
  categories: string[];
  adultContent: boolean;
  aiDisclosure: AiDisclosureSettings;
}

interface BookAssets {
  manuscriptPath: string;
  coverPath: string;
  enableDrm: boolean;
}

interface BookPricing {
  marketplace: string;
  royaltyPlan: string;
  listPriceGbp: number;
  enrollKdpSelect: boolean;
}

interface AutomationGuardOptions {
  stopBeforePublish: boolean;
  dryRun: boolean;
  explicitProductionPublishConfirmed: boolean;
}

interface BookProject {
  projectId: string;
  format: string;
  metadata: BookMetadata;
  assets: BookAssets;
  pricing: BookPricing;
  automation: AutomationGuardOptions;
  stage: number | string;
  updatedAtUtc: string;
}

interface GuardStatus {
  stopBeforePublish: boolean;
  dryRun: boolean;
  phase1DomVerified: boolean;
  userDataDir: string;
  projectsDir: string;
  safeTerminus: string;
}

interface KdpRunLogEntry {
  timestampUtc: string;
  stage: string;
  message: string;
  isGuardEvent: boolean;
}

interface FileCheckInfo {
  exists: boolean;
  fileName: string;
  sizeBytes: number;
}

type EditorTab = 'details' | 'assets' | 'pricing';

const DEFAULT_GUARD: GuardStatus = {
  stopBeforePublish: true,
  dryRun: true,
  phase1DomVerified: false,
  userDataDir: '%LOCALAPPDATA%\\DtwBookPublisher\\browser-profile',
  projectsDir: '%LOCALAPPDATA%\\DtwBookPublisher\\projects',
  safeTerminus: 'Save as Draft',
};

function createBlankProject(sample = false): BookProject {
  return {
    projectId: crypto.randomUUID(),
    format: 'ebook',
    metadata: {
      language: 'English',
      title: sample ? "The Lantern at Moor's Edge (Test Draft)" : '',
      subtitle: sample ? 'A Coastal Village Mystery' : '',
      authorFirstName: sample ? 'Auntie' : '',
      authorLastName: sample ? 'DTW' : '',
      descriptionHtml: sample
        ? '<p>A quiet coastal village holds a lantern-lit secret from fifty winters ago.</p>'
        : '',
      keywords: sample ? ['cozy mystery', 'british coast', 'village secrets'] : [],
      categories: sample ? ['Fiction > Mystery & Detective > Cozy'] : [],
      adultContent: false,
      aiDisclosure: {
        text: 'None',
        images: 'None',
        translations: 'None',
      },
    },
    assets: {
      manuscriptPath: '',
      coverPath: '',
      enableDrm: false,
    },
    pricing: {
      marketplace: 'amazon.co.uk',
      royaltyPlan: '70',
      listPriceGbp: 2.99,
      enrollKdpSelect: false,
    },
    automation: {
      stopBeforePublish: true,
      dryRun: true,
      explicitProductionPublishConfirmed: false,
    },
    stage: 'Draft',
    updatedAtUtc: new Date().toISOString(),
  };
}

export default function App() {
  const [theme, setTheme] = useState<'dark' | 'paper'>('dark');
  const [guard, setGuard] = useState<GuardStatus>(DEFAULT_GUARD);
  const [projects, setProjects] = useState<BookProject[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [editorTab, setEditorTab] = useState<EditorTab>('details');
  const [draft, setDraft] = useState<BookProject | null>(null);
  const [keywordsText, setKeywordsText] = useState('');
  const [categoriesText, setCategoriesText] = useState('');
  const [manuscriptInfo, setManuscriptInfo] = useState<FileCheckInfo | null>(null);
  const [coverInfo, setCoverInfo] = useState<FileCheckInfo | null>(null);
  const [coverVersion, setCoverVersion] = useState(0);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<{ text: string; isError?: boolean } | null>(null);
  const [logs, setLogs] = useState<KdpRunLogEntry[]>([
    {
      timestampUtc: new Date().toISOString(),
      stage: 'HardStopGuard',
      message: 'StopBeforePublish=true | DryRun=true — Save as Draft terminus enforced.',
      isGuardEvent: true,
    },
  ]);

  useEffect(() => {
    document.documentElement.dataset.theme = theme === 'paper' ? 'paper' : '';
  }, [theme]);

  async function refreshAll() {
    try {
      const [guardRes, projRes] = await Promise.all([
        fetch('/api/kdp/guard-status'),
        fetch('/api/projects'),
      ]);
      if (guardRes.ok) {
        setGuard(await guardRes.json());
      }
      if (projRes.ok) {
        const list: BookProject[] = await projRes.json();
        setProjects(list);
      }
    } catch {
      setNotice({
        text: 'Local C# host not detected yet — running in UI preview mode.',
        isError: false,
      });
    }
  }

  useEffect(() => {
    void refreshAll();
  }, []);

  function openProject(project: BookProject) {
    setSelectedId(project.projectId);
    setDraft(structuredClone(project));
    setKeywordsText((project.metadata.keywords ?? []).join(', '));
    setCategoriesText((project.metadata.categories ?? []).join('\n'));
    setEditorTab('details');
    setNotice(null);
    void checkLocalFile(project.assets.manuscriptPath, setManuscriptInfo);
    void checkLocalFile(project.assets.coverPath, setCoverInfo);
  }

  async function checkLocalFile(path: string, setter: (info: FileCheckInfo | null) => void) {
    if (!path.trim()) {
      setter(null);
      return;
    }
    try {
      const res = await fetch(`/api/system/file-info?path=${encodeURIComponent(path.trim())}`);
      if (res.ok) {
        setter(await res.json());
      }
    } catch {
      setter(null);
    }
  }

  async function handleCreateNew(sample: boolean) {
    const fresh = createBlankProject(sample);
    if (!sample) {
      fresh.metadata.title = 'Untitled Book Draft';
    }
    setBusy(true);
    try {
      const res = await fetch('/api/projects', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(fresh),
      });
      if (res.ok) {
        const saved: BookProject = await res.json();
        await refreshAll();
        openProject(saved);
        setNotice({ text: `Created local draft "${saved.metadata.title}".` });
      } else {
        const errText = await res.text().catch(() => '');
        setNotice({
          text: `Could not save new project to local host (HTTP ${res.status}${errText ? `: ${errText.slice(0, 140)}` : ''}).`,
          isError: true,
        });
      }
    } catch {
      setProjects((prev) => [fresh, ...prev]);
      openProject(fresh);
    } finally {
      setBusy(false);
    }
  }

  async function handleSaveDraft(): Promise<BookProject | null> {
    if (!draft) return null;
    const payload: BookProject = {
      ...draft,
      metadata: {
        ...draft.metadata,
        keywords: keywordsText
          .split(',')
          .map((k) => k.trim())
          .filter(Boolean)
          .slice(0, 7),
        categories: categoriesText
          .split('\n')
          .map((c) => c.trim())
          .filter(Boolean)
          .slice(0, 3),
      },
      automation: {
        stopBeforePublish: true,
        dryRun: true,
        explicitProductionPublishConfirmed: false,
      },
    };

    setBusy(true);
    try {
      const res = await fetch(`/api/projects/${encodeURIComponent(payload.projectId)}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      });
      if (!res.ok) {
        setNotice({ text: 'Failed to save changes.', isError: true });
        return null;
      }
      const saved: BookProject = await res.json();
      setDraft(saved);
      setCoverVersion((v) => v + 1);
      await refreshAll();
      setNotice({ text: `Saved "${saved.metadata.title || 'Untitled'}" locally.` });
      return saved;
    } catch {
      setNotice({ text: 'Local host unavailable while saving.', isError: true });
      return null;
    } finally {
      setBusy(false);
    }
  }

  async function handleDeleteProject(projectId: string) {
    setBusy(true);
    try {
      await fetch(`/api/projects/${encodeURIComponent(projectId)}`, { method: 'DELETE' });
      if (selectedId === projectId) {
        setSelectedId(null);
        setDraft(null);
      }
      await refreshAll();
      setNotice({ text: 'Deleted local draft.' });
    } finally {
      setBusy(false);
    }
  }

  async function handleBrowseFile(kind: 'manuscript' | 'cover') {
    if (!draft) return;
    try {
      const res = await fetch('/api/system/pick-file', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ kind }),
      });
      if (!res.ok) return;
      const data = await res.json();
      if (!data.cancelled && data.path) {
        if (kind === 'manuscript') {
          setDraft({ ...draft, assets: { ...draft.assets, manuscriptPath: data.path } });
          void checkLocalFile(data.path, setManuscriptInfo);
        } else {
          setDraft({ ...draft, assets: { ...draft.assets, coverPath: data.path } });
          void checkLocalFile(data.path, setCoverInfo);
        }
      }
    } catch {
      setNotice({ text: 'Desktop file picker requires the Windows app host.', isError: true });
    }
  }

  async function handleRunPipeline(mode: 'simulate' | 'live') {
    const saved = await handleSaveDraft();
    if (!saved) return;

    setBusy(true);
    setNotice(null);
    const endpoint = mode === 'simulate' ? '/api/kdp/simulate-draft' : '/api/kdp/run-draft';
    try {
      const res = await fetch(endpoint, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(saved),
      });
      const data = await res.json();
      if (!res.ok) {
        const msg = data?.error || 'Guard blocked automation run.';
        setLogs((prev) => [
          {
            timestampUtc: new Date().toISOString(),
            stage: 'HardStopGuard',
            message: msg,
            isGuardEvent: true,
          },
          ...prev,
        ]);
        setNotice({ text: msg, isError: true });
        return;
      }
      if (Array.isArray(data.logs)) {
        setLogs(data.logs);
      }
      setNotice({ text: data.summary || 'Pipeline completed safely at Save as Draft.' });
    } catch {
      setNotice({ text: 'Could not reach local KDP automation service.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  const estimatedRoyaltyGbp = useMemo(() => {
    if (!draft) return 0;
    const price = Number(draft.pricing.listPriceGbp) || 0;
    const rate = draft.pricing.royaltyPlan === '70' ? 0.7 : 0.35;
    return Math.max(0, price * rate);
  }, [draft]);

  return (
    <div className="app-shell">
      <header className="topbar">
        <div>
          <h1 className="brand-title">DTW Book Publisher</h1>
          <p className="brand-subtitle">
            Local Amazon KDP Uploader &amp; Book Desk — Human Authorship First
          </p>
        </div>
        <div className="topbar-actions">
          <span className={`status-pill ${guard.phase1DomVerified ? '' : 'warn'}`}>
            {guard.phase1DomVerified ? 'KDP DOM VERIFIED' : 'PHASE 1 RECON PENDING'}
          </span>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => setTheme((prev) => (prev === 'dark' ? 'paper' : 'dark'))}
          >
            {theme === 'dark' ? 'Switch to Paper Light' : 'Switch to Dark Mode'}
          </button>
        </div>
      </header>

      <section className="guard-banner" aria-label="Safety Hard Stop Guard">
        <div>
          <span className="guard-badge">
            HARD STOP GUARD ACTIVE — Stops at {guard.safeTerminus}
          </span>
          <p className="card-meta" style={{ margin: '6px 0 0' }}>
            Amazon KDP has no sandbox. StopBeforePublish={String(guard.stopBeforePublish)} · DryRun=
            {String(guard.dryRun)} · Profile stored safely at <code>{guard.userDataDir}</code>
          </p>
        </div>
        {draft && (
          <button
            type="button"
            className="btn-secondary"
            onClick={() => {
              setSelectedId(null);
              setDraft(null);
              setNotice(null);
            }}
          >
            ← Back to My Books
          </button>
        )}
      </section>

      {notice && (
        <div className={`toast-bar ${notice.isError ? 'error' : ''}`} role="status">
          {notice.text}
        </div>
      )}

      {!draft ? (
        <section>
          <div className="section-header">
            <h2 className="section-title">My Books ({projects.length})</h2>
            <div className="topbar-actions">
              <button
                type="button"
                className="btn-secondary"
                disabled={busy}
                onClick={() => void handleCreateNew(true)}
              >
                + Load Sample Test Book
              </button>
              <button
                type="button"
                className="btn-primary"
                disabled={busy}
                onClick={() => void handleCreateNew(false)}
              >
                + New Book
              </button>
            </div>
          </div>

          {projects.length === 0 ? (
            <div className="card">
              <h3 className="card-title">No local book drafts yet</h3>
              <p className="card-meta">
                Click <strong>+ New Book</strong> to start a real book or{' '}
                <strong>+ Load Sample Test Book</strong> to test the full 3-step KDP workflow and
                Hard-Stop Guard simulation. All drafts stay locally in{' '}
                <code>{guard.projectsDir}</code>.
              </p>
            </div>
          ) : (
            <div className="grid-books">
              {projects.map((book) => (
                <article key={book.projectId} className="card">
                  <h3 className="card-title">{book.metadata.title || 'Untitled Book Draft'}</h3>
                  <p className="card-meta">
                    {book.format === 'paperback' ? 'Paperback' : 'Kindle eBook'} · £
                    {Number(book.pricing.listPriceGbp || 0).toFixed(2)} ·{' '}
                    {book.metadata.authorFirstName || book.metadata.authorLastName
                      ? `${book.metadata.authorFirstName} ${book.metadata.authorLastName}`.trim()
                      : 'Author not set'}
                  </p>
                  <span className="status-pill">
                    AI Text: {book.metadata.aiDisclosure?.text || 'None'}
                  </span>
                  <div className="card-actions">
                    <button
                      type="button"
                      className="btn-primary"
                      onClick={() => openProject(book)}
                    >
                      Open Book
                    </button>
                    <button
                      type="button"
                      className="btn-danger"
                      disabled={busy}
                      onClick={() => void handleDeleteProject(book.projectId)}
                    >
                      Delete
                    </button>
                  </div>
                </article>
              ))}
            </div>
          )}
        </section>
      ) : (
        <section>
          <div className="section-header">
            <h2 className="section-title">
              {draft.metadata.title || 'Untitled Book Draft'}
            </h2>
            <button
              type="button"
              className="btn-primary"
              disabled={busy}
              onClick={() => void handleSaveDraft()}
            >
              Save Local Draft
            </button>
          </div>

          <div className="tab-bar" role="tablist">
            <button
              type="button"
              role="tab"
              aria-selected={editorTab === 'details'}
              className={`tab-btn ${editorTab === 'details' ? 'active' : ''}`}
              onClick={() => setEditorTab('details')}
            >
              1. Details &amp; AI Disclosure
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={editorTab === 'assets'}
              className={`tab-btn ${editorTab === 'assets' ? 'active' : ''}`}
              onClick={() => setEditorTab('assets')}
            >
              2. Manuscript &amp; Cover
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={editorTab === 'pricing'}
              className={`tab-btn ${editorTab === 'pricing' ? 'active' : ''}`}
              onClick={() => setEditorTab('pricing')}
            >
              3. Pricing &amp; Safe KDP Run
            </button>
          </div>

          {editorTab === 'details' && (
            <div className="card grid-form">
              <div className="field">
                <label htmlFor="fmt">Format</label>
                <select
                  id="fmt"
                  value={draft.format}
                  onChange={(e) => setDraft({ ...draft, format: e.target.value })}
                >
                  <option value="ebook">Kindle eBook</option>
                  <option value="paperback">Paperback</option>
                </select>
              </div>
              <div className="field">
                <label htmlFor="lang">Language</label>
                <input
                  id="lang"
                  value={draft.metadata.language}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: { ...draft.metadata, language: e.target.value },
                    })
                  }
                />
              </div>
              <div className="field full">
                <label htmlFor="title">Book Title</label>
                <input
                  id="title"
                  value={draft.metadata.title}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: { ...draft.metadata, title: e.target.value },
                    })
                  }
                />
              </div>
              <div className="field full">
                <label htmlFor="subtitle">Subtitle (Optional)</label>
                <input
                  id="subtitle"
                  value={draft.metadata.subtitle}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: { ...draft.metadata, subtitle: e.target.value },
                    })
                  }
                />
              </div>
              <div className="field">
                <label htmlFor="author-first">Author First Name</label>
                <input
                  id="author-first"
                  value={draft.metadata.authorFirstName}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: { ...draft.metadata, authorFirstName: e.target.value },
                    })
                  }
                />
              </div>
              <div className="field">
                <label htmlFor="author-last">Author Last Name</label>
                <input
                  id="author-last"
                  value={draft.metadata.authorLastName}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: { ...draft.metadata, authorLastName: e.target.value },
                    })
                  }
                />
              </div>
              <div className="field full">
                <label htmlFor="blurb">Book Description / Blurb (HTML or plain text)</label>
                <textarea
                  id="blurb"
                  value={draft.metadata.descriptionHtml}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: { ...draft.metadata, descriptionHtml: e.target.value },
                    })
                  }
                />
              </div>
              <div className="field full">
                <label htmlFor="keywords">Keywords (up to 7, comma-separated)</label>
                <input
                  id="keywords"
                  value={keywordsText}
                  onChange={(e) => setKeywordsText(e.target.value)}
                  placeholder="cozy mystery, british coast, village detective"
                />
              </div>
              <div className="field full">
                <label htmlFor="categories">Categories (up to 3, one per line)</label>
                <textarea
                  id="categories"
                  value={categoriesText}
                  onChange={(e) => setCategoriesText(e.target.value)}
                  placeholder="Fiction > Mystery & Detective > Cozy"
                />
              </div>
              <div className="field">
                <label htmlFor="ai-text">KDP AI Disclosure — Text</label>
                <select
                  id="ai-text"
                  value={draft.metadata.aiDisclosure.text}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: {
                        ...draft.metadata,
                        aiDisclosure: { ...draft.metadata.aiDisclosure, text: e.target.value },
                      },
                    })
                  }
                >
                  <option value="None">None (100% Human Written)</option>
                  <option value="AI-Assisted">AI-Assisted (Editorial suggestions only)</option>
                  <option value="AI-Generated">AI-Generated</option>
                </select>
              </div>
              <div className="field">
                <label htmlFor="ai-images">KDP AI Disclosure — Cover / Images</label>
                <select
                  id="ai-images"
                  value={draft.metadata.aiDisclosure.images}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: {
                        ...draft.metadata,
                        aiDisclosure: { ...draft.metadata.aiDisclosure, images: e.target.value },
                      },
                    })
                  }
                >
                  <option value="None">None</option>
                  <option value="AI-Assisted">AI-Assisted</option>
                  <option value="AI-Generated">AI-Generated</option>
                </select>
              </div>
              <div className="field">
                <label htmlFor="ai-trans">KDP AI Disclosure — Translations</label>
                <select
                  id="ai-trans"
                  value={draft.metadata.aiDisclosure.translations}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      metadata: {
                        ...draft.metadata,
                        aiDisclosure: {
                          ...draft.metadata.aiDisclosure,
                          translations: e.target.value,
                        },
                      },
                    })
                  }
                >
                  <option value="None">None</option>
                  <option value="AI-Assisted">AI-Assisted</option>
                  <option value="AI-Generated">AI-Generated</option>
                </select>
              </div>
              <div className="field full">
                <label className="checkbox-row">
                  <input
                    type="checkbox"
                    checked={draft.metadata.adultContent}
                    onChange={(e) =>
                      setDraft({
                        ...draft,
                        metadata: { ...draft.metadata, adultContent: e.target.checked },
                      })
                    }
                  />
                  Contains sexually explicit or adult-only content
                </label>
              </div>
            </div>
          )}

          {editorTab === 'assets' && (
            <div className="card grid-form">
              <div className="field full">
                <label htmlFor="manuscript-path">Manuscript File (.docx, .epub, .rtf, .pdf)</label>
                <div className="file-row">
                  <input
                    id="manuscript-path"
                    value={draft.assets.manuscriptPath}
                    onChange={(e) => {
                      const val = e.target.value;
                      setDraft({ ...draft, assets: { ...draft.assets, manuscriptPath: val } });
                      void checkLocalFile(val, setManuscriptInfo);
                    }}
                    placeholder="C:\Users\...\Documents\MyBook.docx"
                  />
                  <button
                    type="button"
                    className="btn-secondary"
                    onClick={() => void handleBrowseFile('manuscript')}
                  >
                    Browse...
                  </button>
                </div>
                {manuscriptInfo && (
                  <p className="card-meta" style={{ marginTop: 4 }}>
                    {manuscriptInfo.exists
                      ? `Verified on disk: ${manuscriptInfo.fileName} (${Math.max(1, Math.round(manuscriptInfo.sizeBytes / 1024))} KB)`
                      : 'File not found at that path yet.'}
                  </p>
                )}
              </div>

              <div className="field full">
                <label htmlFor="cover-path">Cover Image (.jpg, .png, .webp)</label>
                <div className="file-row">
                  <input
                    id="cover-path"
                    value={draft.assets.coverPath}
                    onChange={(e) => {
                      const val = e.target.value;
                      setDraft({ ...draft, assets: { ...draft.assets, coverPath: val } });
                      void checkLocalFile(val, setCoverInfo);
                    }}
                    placeholder="C:\Users\...\Pictures\Cover.jpg"
                  />
                  <button
                    type="button"
                    className="btn-secondary"
                    onClick={() => void handleBrowseFile('cover')}
                  >
                    Browse...
                  </button>
                </div>
                {coverInfo && (
                  <p className="card-meta" style={{ marginTop: 4 }}>
                    {coverInfo.exists
                      ? `Verified on disk: ${coverInfo.fileName} (${Math.max(1, Math.round(coverInfo.sizeBytes / 1024))} KB)`
                      : 'Cover image not found at that path yet.'}
                  </p>
                )}
                {coverInfo?.exists && (
                  <img
                    className="cover-preview"
                    src={`/api/projects/${encodeURIComponent(draft.projectId)}/cover-preview?v=${coverVersion}`}
                    alt="Selected book cover preview"
                  />
                )}
              </div>

              <div className="field full">
                <label className="checkbox-row">
                  <input
                    type="checkbox"
                    checked={draft.assets.enableDrm}
                    onChange={(e) =>
                      setDraft({
                        ...draft,
                        assets: { ...draft.assets, enableDrm: e.target.checked },
                      })
                    }
                  />
                  Enable Digital Rights Management (DRM) on Kindle eBook
                </label>
              </div>
            </div>
          )}

          {editorTab === 'pricing' && (
            <div className="card">
              <div className="grid-form">
                <div className="field">
                  <label htmlFor="marketplace">Primary Marketplace</label>
                  <select
                    id="marketplace"
                    value={draft.pricing.marketplace}
                    onChange={(e) =>
                      setDraft({
                        ...draft,
                        pricing: { ...draft.pricing, marketplace: e.target.value },
                      })
                    }
                  >
                    <option value="amazon.co.uk">Amazon.co.uk (UK)</option>
                    <option value="amazon.com">Amazon.com (US)</option>
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="royalty">Royalty Plan</label>
                  <select
                    id="royalty"
                    value={draft.pricing.royaltyPlan}
                    onChange={(e) =>
                      setDraft({
                        ...draft,
                        pricing: { ...draft.pricing, royaltyPlan: e.target.value },
                      })
                    }
                  >
                    <option value="70">70% Royalty (recommended £1.99–£9.99)</option>
                    <option value="35">35% Royalty</option>
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="price">List Price (£ GBP)</label>
                  <input
                    id="price"
                    type="number"
                    step="0.01"
                    min="0.99"
                    value={draft.pricing.listPriceGbp}
                    onChange={(e) =>
                      setDraft({
                        ...draft,
                        pricing: {
                          ...draft.pricing,
                          listPriceGbp: Number.parseFloat(e.target.value) || 0,
                        },
                      })
                    }
                  />
                </div>
              </div>

              <label className="checkbox-row">
                <input
                  type="checkbox"
                  checked={draft.pricing.enrollKdpSelect}
                  onChange={(e) =>
                    setDraft({
                      ...draft,
                      pricing: { ...draft.pricing, enrollKdpSelect: e.target.checked },
                    })
                  }
                />
                Enroll in KDP Select (90-day Kindle exclusivity)
              </label>

              <div className="royalty-box">
                <div>
                  <strong>Estimated Royalty per Sale</strong>
                  <p className="card-meta" style={{ margin: '4px 0 0' }}>
                    {draft.pricing.royaltyPlan}% plan on {draft.pricing.marketplace} (before small
                    delivery fee on 70% eBook downloads)
                  </p>
                </div>
                <div className="royalty-value">£{estimatedRoyaltyGbp.toFixed(2)}</div>
              </div>

              <div className="card-actions" style={{ marginTop: 20 }}>
                <button
                  type="button"
                  className="btn-primary"
                  disabled={busy}
                  onClick={() => void handleRunPipeline('simulate')}
                >
                  Run Safe Dry-Run Simulation (Stops at Draft)
                </button>
                <button
                  type="button"
                  className="btn-secondary"
                  disabled={busy}
                  onClick={() => void handleRunPipeline('live')}
                >
                  Launch Live KDP Draft Run (Playwright)
                </button>
              </div>
            </div>
          )}
        </section>
      )}

      <section>
        <div className="section-header">
          <h2 className="section-title">Developer / Playwright Guard Log</h2>
        </div>
        <div className="log-box">
          {logs.map((entry, idx) => (
            <div key={idx} className={`log-line ${entry.isGuardEvent ? 'guard' : ''}`}>
              [{entry.stage}] {entry.message}
            </div>
          ))}
        </div>
      </section>
    </div>
  );
}
