import { useEffect, useState } from 'react';

interface BookDraftSummary {
  projectId: string;
  format: 'ebook' | 'paperback';
  title: string;
  author: string;
  stage: string;
  listPriceGbp: number;
  aiText: string;
}

interface GuardStatus {
  stopBeforePublish: boolean;
  dryRun: boolean;
  phase1DomVerified: boolean;
  safeTerminus: string;
}

const DEFAULT_GUARD: GuardStatus = {
  stopBeforePublish: true,
  dryRun: true,
  phase1DomVerified: false,
  safeTerminus: 'Save as Draft',
};

const INITIAL_SAMPLE_BOOKS: BookDraftSummary[] = [
  {
    projectId: 'sample-001',
    format: 'ebook',
    title: 'Sample Draft Book (Template)',
    author: 'Auntie DTW',
    stage: 'Draft — Ready for Phase 1 Recon',
    listPriceGbp: 2.99,
    aiText: 'None (Human Written)',
  },
];

export default function App() {
  const [books, setBooks] = useState<BookDraftSummary[]>(INITIAL_SAMPLE_BOOKS);
  const [guard, setGuard] = useState<GuardStatus>(DEFAULT_GUARD);
  const [showNewForm, setShowNewForm] = useState(false);
  const [showPlaywrightLog, setShowPlaywrightLog] = useState(true);
  const [newTitle, setNewTitle] = useState('');
  const [newFormat, setNewFormat] = useState<'ebook' | 'paperback'>('ebook');
  const [newPrice, setNewPrice] = useState('2.99');
  const [logs, setLogs] = useState<string[]>([
    '[Guard] StopBeforePublish = true | DryRun = true (Save as Draft terminus enforced)',
    '[Recon] Phase 1 live KDP DOM recon pending — selectors guarded by KdpDomSelectors',
  ]);

  useEffect(() => {
    fetch('/api/kdp/guard-status')
      .then((res) => (res.ok ? res.json() : null))
      .then((data) => {
        if (data && typeof data.stopBeforePublish === 'boolean') {
          setGuard(data);
        }
      })
      .catch(() => {
        // Offline UI preview mode: keep default hard-stop guard active.
      });
  }, []);

  function handleCreateDraft(event: React.FormEvent) {
    event.preventDefault();
    const trimmed = newTitle.trim();
    if (!trimmed) return;

    const draft: BookDraftSummary = {
      projectId: crypto.randomUUID(),
      format: newFormat,
      title: trimmed,
      author: 'Auntie DTW',
      stage: 'Draft — Metadata Pending',
      listPriceGbp: Number.parseFloat(newPrice) || 2.99,
      aiText: 'None (Human Written)',
    };

    setBooks((prev) => [draft, ...prev]);
    setLogs((prev) => [
      `[ProjectStore] Added local draft "${trimmed}" (${newFormat}) with StopBeforePublish=true`,
      ...prev,
    ]);
    setNewTitle('');
    setShowNewForm(false);
  }

  return (
    <div className="app-shell">
      <header className="topbar">
        <div>
          <h1 className="brand-title">DTW Book Publisher</h1>
          <p className="brand-subtitle">
            Local Amazon KDP Uploader &amp; Book Desk — Human Authorship First
          </p>
        </div>
        <span className="status-pill">
          {guard.phase1DomVerified ? 'KDP DOM VERIFIED' : 'PHASE 1 RECON READY'}
        </span>
      </header>

      <section className="guard-banner" aria-label="Safety Hard Stop Guard">
        <div>
          <span className="guard-badge">
            HARD STOP GUARD ACTIVE — Stops at {guard.safeTerminus}
          </span>
          <p className="card-meta" style={{ margin: '6px 0 0' }}>
            Amazon KDP has no sandbox. StopBeforePublish={String(guard.stopBeforePublish)} and
            DryRun={String(guard.dryRun)} prevent clicking the final Publish button.
          </p>
        </div>
        <button
          type="button"
          className="btn-secondary"
          onClick={() => setShowPlaywrightLog((prev) => !prev)}
        >
          {showPlaywrightLog ? 'Hide Playwright Log' : 'Show Playwright Log'}
        </button>
      </section>

      <section>
        <div className="section-header">
          <h2 className="section-title">My Books</h2>
          <button
            type="button"
            className="btn-primary"
            onClick={() => setShowNewForm((prev) => !prev)}
          >
            {showNewForm ? 'Cancel' : '+ New Book'}
          </button>
        </div>

        {showNewForm && (
          <form className="card new-book-form" onSubmit={handleCreateDraft}>
            <div className="field">
              <label htmlFor="book-title">Book Title</label>
              <input
                id="book-title"
                type="text"
                placeholder="Enter your book title"
                value={newTitle}
                onChange={(e) => setNewTitle(e.target.value)}
                required
              />
            </div>
            <div className="field">
              <label htmlFor="book-format">KDP Format</label>
              <select
                id="book-format"
                value={newFormat}
                onChange={(e) => setNewFormat(e.target.value as 'ebook' | 'paperback')}
              >
                <option value="ebook">Kindle eBook</option>
                <option value="paperback">Paperback</option>
              </select>
            </div>
            <div className="field">
              <label htmlFor="book-price">List Price (GBP)</label>
              <input
                id="book-price"
                type="number"
                step="0.01"
                min="0.99"
                value={newPrice}
                onChange={(e) => setNewPrice(e.target.value)}
              />
            </div>
            <div className="field" style={{ justifyContent: 'flex-end' }}>
              <button type="submit" className="btn-primary">
                Create Local Draft
              </button>
            </div>
          </form>
        )}

        <div className="grid-books">
          {books.map((book) => (
            <article key={book.projectId} className="card">
              <h3 className="card-title">{book.title}</h3>
              <p className="card-meta">
                {book.format === 'ebook' ? 'Kindle eBook' : 'Paperback'} · £
                {book.listPriceGbp.toFixed(2)} · {book.aiText}
              </p>
              <span className="status-pill">{book.stage}</span>
            </article>
          ))}
        </div>
      </section>

      <section>
        <div className="section-header">
          <h2 className="section-title">3-Step Deterministic KDP Pipeline</h2>
        </div>
        <div className="grid-steps">
          <article className="card">
            <h3 className="card-title">1. Book Details &amp; AI Disclosure</h3>
            <p className="card-meta">
              Title, subtitle, author name, blurb HTML, 7 keywords, categories, and mandatory KDP
              AI-generated content declaration.
            </p>
          </article>
          <article className="card">
            <h3 className="card-title">2. Manuscript &amp; Cover Assets</h3>
            <p className="card-meta">
              Attach local manuscript (.docx/.epub) and cover art directly via Playwright file
              inputs, keeping all manuscripts strictly off Git.
            </p>
          </article>
          <article className="card">
            <h3 className="card-title">3. Pricing &amp; Safe Draft Terminus</h3>
            <p className="card-meta">
              Configure marketplace, 35%/70% royalty plan, and GBP list price — then click Save as
              Draft and stop before Publish.
            </p>
          </article>
        </div>
      </section>

      {showPlaywrightLog && (
        <section>
          <div className="section-header">
            <h2 className="section-title">Developer / Playwright Guard Log</h2>
          </div>
          <div className="log-box">
            {logs.map((line, index) => (
              <div key={index}>{line}</div>
            ))}
          </div>
        </section>
      )}
    </div>
  );
}
