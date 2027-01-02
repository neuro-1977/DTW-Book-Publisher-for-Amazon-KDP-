import { useEffect, useMemo, useRef, useState } from 'react';
import RichWritingDesk, {
  AuthorCraftMemory,
  ChapterReviewState,
  ChapterRevisionSnapshot,
  DeterministicPreFlightReport,
  EditorialPatchOp,
  LivingCastEntry,
} from './components/RichWritingDesk';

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

interface StoryBibleEntry {
  id: string;
  kind: string;
  name: string;
  role: string;
  disposition: string;
  notes: string;
}

interface PaperbackOptions {
  useFreeKdpIsbn: boolean;
  inkAndPaperType: string;
  trimSize: string;
  bleed: string;
  coverFinish: string;
}

interface BookProject {
  projectId: string;
  format: string;
  metadata: BookMetadata;
  assets: BookAssets;
  paperback?: PaperbackOptions;
  pricing: BookPricing;
  automation: AutomationGuardOptions;
  storyBible: StoryBibleEntry[];
  livingCast?: LivingCastEntry[];
  craftPreferences?: AuthorCraftMemory;
  revisionSnapshots?: ChapterRevisionSnapshot[];
  userLockedFields?: string[];
  customChapterHeadings?: Record<string, string>;
  unstructuredFallbackActive?: boolean;
  finalEditorialPassCompleted: boolean;
  stage: number | string;
  updatedAtUtc: string;
}

const DEFAULT_CRAFT_PREFS: AuthorCraftMemory = {
  spellingVariant: 'UK',
  intentionalWords: [],
  styleNotes: '',
  preferredAiProvider: 'auto',
};

interface BlurbOption {
  style: string;
  label: string;
  blurbHtml: string;
}

interface DetectedSection {
  heading: string;
  characterOffset: number;
  endOffset: number;
  wordCount: number;
}

interface HeuristicScanReport {
  usedUnstructuredFallback: boolean;
  fallbackReason: string;
  metadataBlockCount: number;
  headingBlockCount: number;
  sceneShiftCount: number;
  dialogueBlockCount: number;
  proseBlockCount: number;
  backstoryCues?: Array<{ entityName: string; cueKind: string; excerpt: string }>;
}

interface ManuscriptAnalysisResult {
  wordCount: number;
  estimatedReadingMinutes: number;
  sections: DetectedSection[];
  blurbOptions: BlurbOption[];
  suggestedKeywords: string[];
  candidateNames: string[];
  suggestedContinuityEntries: StoryBibleEntry[];
  preFlight?: DeterministicPreFlightReport | null;
  suggestedTitle?: string;
  suggestedSubtitle?: string;
  suggestedAuthorFirstName?: string;
  suggestedAuthorLastName?: string;
  suggestedCategories?: string[];
  unresolvedFields?: string[];
  heuristicScan?: HeuristicScanReport | null;
  presetFieldsApplied?: string[];
}

function isPresetPlaceholder(value: string | undefined): boolean {
  return (value || '').trim().toUpperCase().startsWith('[CHANGE ME:');
}

function isPlaceholderBookTitle(title: string | undefined): boolean {
  const t = (title || '').trim().toLowerCase();
  return !t || isPresetPlaceholder(title) || t === 'untitled book draft' || t === 'untitled' || t === 'new book';
}

function isFieldUserLocked(project: BookProject | null | undefined, fieldKey: string): boolean {
  return (project?.userLockedFields ?? []).some((k) => k.toLowerCase() === fieldKey.toLowerCase());
}

function withUserFieldLock(existing: string[] | undefined, fieldKey: string, value: string | undefined): string[] {
  const set = new Set((existing ?? []).map((k) => k.trim()).filter(Boolean));
  const v = (value || '').trim();
  if (v && !isPresetPlaceholder(v) && !(fieldKey === 'title' && isPlaceholderBookTitle(v))) {
    set.add(fieldKey);
  }
  return Array.from(set);
}

function normalizeHeadingMatch(text: string): string {
  return (text || '').trim().toLowerCase().replace(/\s+/g, ' ');
}

function computeHtmlSectionRanges(
  nodes: Element[],
  sections: DetectedSection[]
): Array<{ start: number; end: number } | null> {
  const starts: Array<number | null> = [];
  let cursor = 0;
  for (const sec of sections) {
    const target = normalizeHeadingMatch(sec.heading);
    let found: number | null = null;
    if (target) {
      for (let i = cursor; i < nodes.length; i++) {
        const txt = normalizeHeadingMatch(nodes[i].textContent || '');
        if (txt === target || (txt.startsWith(target) && txt.length <= target.length + 24)) {
          found = i;
          cursor = i + 1;
          break;
        }
      }
    }
    starts.push(found);
  }

  return starts.map((start, idx) => {
    if (start === null) return null;
    let end = nodes.length;
    for (let j = idx + 1; j < starts.length; j++) {
      if (starts[j] !== null) {
        end = starts[j]!;
        break;
      }
    }
    return { start, end };
  });
}

function splitRichHtmlSection(
  fullHtml: string,
  sections: DetectedSection[],
  activeIdx: number
): string | null {
  if (!fullHtml.trim() || activeIdx < 0 || activeIdx >= sections.length) return null;
  try {
    const doc = new DOMParser().parseFromString(fullHtml, 'text/html');
    const nodes = Array.from(doc.body.children);
    if (nodes.length === 0) return null;
    const ranges = computeHtmlSectionRanges(nodes, sections);
    const range = ranges[activeIdx];
    if (!range) return null;
    return nodes
      .slice(range.start, range.end)
      .map((n) => n.outerHTML)
      .join('\n');
  } catch {
    return null;
  }
}

function mergeRichHtmlSection(
  fullHtml: string,
  sections: DetectedSection[],
  activeIdx: number,
  nextSliceHtml: string
): string | null {
  if (!fullHtml.trim() || activeIdx < 0 || activeIdx >= sections.length) return null;
  try {
    const doc = new DOMParser().parseFromString(fullHtml, 'text/html');
    const nodes = Array.from(doc.body.children);
    if (nodes.length === 0) return null;
    const ranges = computeHtmlSectionRanges(nodes, sections);
    const range = ranges[activeIdx];
    if (!range) return null;
    const beforeHtml = nodes.slice(0, range.start).map((n) => n.outerHTML).join('\n');
    const afterHtml = nodes.slice(range.end).map((n) => n.outerHTML).join('\n');
    return [beforeHtml, nextSliceHtml.trim(), afterHtml].filter(Boolean).join('\n');
  } catch {
    return null;
  }
}

interface GeminiAutofillProposal {
  succeeded: boolean;
  capturedFromGemini: boolean;
  message: string;
  suggestedTitle: string;
  suggestedSubtitle: string;
  suggestedAuthorFirstName: string;
  suggestedAuthorLastName: string;
  blurbOptions: BlurbOption[];
  suggestedKeywords: string[];
  suggestedCategories: string[];
  storyBibleEntries: StoryBibleEntry[];
  rawResponse: string;
}

interface AppUpdateInfo {
  checked: boolean;
  currentVersion: string;
  updateAvailable: boolean;
  latestVersion: string;
  releaseName: string;
  releaseNotes: string;
  downloadUrl: string;
  assetName: string;
  sizeBytes: number;
  publishedAtUtc: string;
  htmlUrl: string;
  error: string;
}

interface KdpPrintGeometry {
  trimSize: string;
  trimWidthInches: number;
  trimHeightInches: number;
  estimatedPages: number;
  spineWidthInches: number;
  spineWidthMm: number;
  fullCoverWidthInches: number;
  fullCoverHeightInches: number;
  fullCoverWidthPx300Dpi: number;
  fullCoverHeightPx300Dpi: number;
  insideGutterMarginInches: number;
  outsideMarginInches: number;
  spineTextAllowed: boolean;
  estimatedPrintCostGbp: number;
  minimumListPriceGbp: number;
}

interface KdpPreflightItem {
  check: string;
  status: string;
  detail: string;
}

interface KdpPreflightReport {
  readyForKdpDraft: boolean;
  passCount: number;
  warnCount: number;
  failCount: number;
  geometry: KdpPrintGeometry;
  items: KdpPreflightItem[];
}

interface RemovableDriveInfo {
  rootPath: string;
  volumeLabel: string;
  freeBytes: number;
  totalBytes: number;
  hasExistingBookshelf: boolean;
  existingBookCount: number;
}

interface ExtensionStatus {
  connected: boolean;
  extensionVersion: string;
  extensionFolder: string;
  tabCount: number;
}

interface KdpTitleSalesRow {
  title: string;
  unitsOrdered: number;
  kenpRead: number;
  estimatedRoyalty: number;
  currency: string;
}

interface KdpSalesSnapshot {
  snapshotId: string;
  capturedAtUtc: string;
  source: string;
  totalUnitsOrdered: number;
  totalKenpRead: number;
  totalEstimatedRoyalty: number;
  currency: string;
  summary: string;
  titles: KdpTitleSalesRow[];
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

interface PromptCatalogItem {
  id: string;
  category: string;
  title: string;
  summary: string;
  template: string;
  requiresExcerpt: boolean;
}

type EditorTab = 'details' | 'assets' | 'pricing' | 'gemini' | 'bible';
type StudioTheme = 'dark' | 'gold' | 'copper' | 'paper';

const DEFAULT_GUARD: GuardStatus = {
  stopBeforePublish: true,
  dryRun: true,
  phase1DomVerified: true,
  userDataDir: '%LOCALAPPDATA%\\DtwBookPublisher\\browser-profile',
  projectsDir: '%LOCALAPPDATA%\\DtwBookPublisher\\projects',
  safeTerminus: 'Save as Draft',
};

function createBlankProject(sample = false): BookProject {
  return {
    projectId: crypto.randomUUID(),
    format: 'paperback',
    metadata: {
      language: 'English',
      title: sample ? "The Lantern at Moor's Edge (Sample)" : '',
      subtitle: sample ? 'A Coastal Village Mystery' : '',
      authorFirstName: sample ? 'Eleanor' : '',
      authorLastName: sample ? 'Vance' : '',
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
    paperback: {
      useFreeKdpIsbn: true,
      inkAndPaperType: 'Black & white interior with cream paper',
      trimSize: '6 x 9 in',
      bleed: 'No Bleed',
      coverFinish: 'Matte',
    },
    pricing: {
      marketplace: 'amazon.co.uk',
      royaltyPlan: '70',
      listPriceGbp: 8.99,
      enrollKdpSelect: false,
    },
    automation: {
      stopBeforePublish: true,
      dryRun: true,
      explicitProductionPublishConfirmed: false,
    },
    storyBible: sample
      ? [
          {
            id: crypto.randomUUID(),
            kind: 'Character',
            name: 'Clara Whitmore',
            role: 'Village Archivist & Amateur Sleuth',
            disposition: 'Observant, warm, quietly relentless when a fact does not add up.',
            notes: 'Lives above the harbour bookshop; inherited her grandfather’s brass lantern.',
          },
          {
            id: crypto.randomUUID(),
            kind: 'Location',
            name: "Moor's Edge Harbour",
            role: 'Primary Setting',
            disposition: 'Wind-swept Cornish cove with cobbled quay and tidal sea-wall.',
            notes: 'High tide cuts off the old smugglers’ causeway after 9 PM.',
          },
        ]
      : [],
    finalEditorialPassCompleted: false,
    stage: 'Draft',
    updatedAtUtc: new Date().toISOString(),
  };
}

export default function App() {
  const [theme, setTheme] = useState<StudioTheme>(() => {
    try {
      const saved = window.localStorage.getItem('dtw_studio_theme');
      if (saved === 'dark' || saved === 'gold' || saved === 'copper' || saved === 'paper') {
        return saved;
      }
    } catch { /* ignore */ }
    return 'dark';
  });
  const [guard, setGuard] = useState<GuardStatus>(DEFAULT_GUARD);
  const [projects, setProjects] = useState<BookProject[]>([]);
  const [shelfFilter, setShelfFilter] = useState('');
  const [bibleFilter, setBibleFilter] = useState('All');
  const [bibleSearch, setBibleSearch] = useState('');
  const [newBibleEntry, setNewBibleEntry] = useState<{
    kind: string;
    name: string;
    role: string;
    disposition: string;
    notes: string;
  }>({ kind: 'Character', name: '', role: '', disposition: '', notes: '' });
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [editorTab, setEditorTab] = useState<EditorTab>('details');
  const [draft, setDraft] = useState<BookProject | null>(null);
  const [keywordsText, setKeywordsText] = useState('');
  const [categoriesText, setCategoriesText] = useState('');
  const [manuscriptInfo, setManuscriptInfo] = useState<FileCheckInfo | null>(null);
  const [coverInfo, setCoverInfo] = useState<FileCheckInfo | null>(null);
  const [coverDims, setCoverDims] = useState<{ w: number; h: number } | null>(null);
  const [catalog, setCatalog] = useState<PromptCatalogItem[]>([]);
  const [catalogFilter, setCatalogFilter] = useState<string>('All');
  const [selectedPromptId, setSelectedPromptId] = useState<string>('editorial-warmup');
  const [excerptText, setExcerptText] = useState<string>('');
  const [renderedPrompt, setRenderedPrompt] = useState<string>('');
  const [manuscriptText, setManuscriptText] = useState<string>('');
  const [manuscriptHtml, setManuscriptHtml] = useState<string>('');
  const [autoSaveState, setAutoSaveState] = useState<'idle' | 'saving' | 'saved'>('saved');
  const [chapterReview, setChapterReview] = useState<ChapterReviewState | null>(null);
  const lastSavedRef = useRef<{ projectId: string; text: string; html: string }>({
    projectId: '',
    text: '',
    html: '',
  });
  const [manuscriptSelection, setManuscriptSelection] = useState<{
    start: number;
    end: number;
    text: string;
  }>({ start: 0, end: 0, text: '' });
  const [analysis, setAnalysis] = useState<ManuscriptAnalysisResult | null>(null);
  const [activeSectionIdx, setActiveSectionIdx] = useState<number | null>(null);
  const [autofillProposal, setAutofillProposal] = useState<GeminiAutofillProposal | null>(null);
  const [editedProposalTitle, setEditedProposalTitle] = useState<string>('');
  const [editedProposalAuthorFirst, setEditedProposalAuthorFirst] = useState<string>('');
  const [editedProposalAuthorLast, setEditedProposalAuthorLast] = useState<string>('');
  const [editedProposalBlurb, setEditedProposalBlurb] = useState<string>('');
  const [editedProposalSubtitle, setEditedProposalSubtitle] = useState<string>('');
  const [editedProposalKeywords, setEditedProposalKeywords] = useState<string>('');
  const [editedProposalCategories, setEditedProposalCategories] = useState<string>('');
  const [selectedBibleIds, setSelectedBibleIds] = useState<Record<string, boolean>>({});
  const [updatedFieldBadges, setUpdatedFieldBadges] = useState<Record<string, 'local' | 'ai' | 'preset'>>({});
  const [chapterRenameInput, setChapterRenameInput] = useState<string>('');
  const [lastScanSummary, setLastScanSummary] = useState<string>('');
  const proposalCardRef = useRef<HTMLDivElement | null>(null);
  const [extStatus, setExtStatus] = useState<ExtensionStatus>({
    connected: false,
    extensionVersion: '',
    extensionFolder: '',
    tabCount: 0,
  });
  const [latestSales, setLatestSales] = useState<KdpSalesSnapshot | null>(null);
  const [updateInfo, setUpdateInfo] = useState<AppUpdateInfo | null>(null);
  const [showUpdateModal, setShowUpdateModal] = useState(false);
  const [downloadingUpdate, setDownloadingUpdate] = useState(false);
  const [updateSavedPath, setUpdateSavedPath] = useState('');
  const [showUsbModal, setShowUsbModal] = useState(false);
  const [usbDrives, setUsbDrives] = useState<RemovableDriveInfo[]>([]);
  const [selectedUsbRoot, setSelectedUsbRoot] = useState('');
  const [includeUsbInstaller, setIncludeUsbInstaller] = useState(true);
  const [usbBusy, setUsbBusy] = useState(false);
  const [usbStatusMsg, setUsbStatusMsg] = useState('');
  const [showChromeSetupModal, setShowChromeSetupModal] = useState(false);
  const [chromeSetupMsg, setChromeSetupMsg] = useState('');
  const [preflightReport, setPreflightReport] = useState<KdpPreflightReport | null>(null);
  const [epubTheme, setEpubTheme] = useState<'classic' | 'modern' | 'cozy'>('classic');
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
    document.documentElement.dataset.theme = theme === 'dark' ? '' : theme;
    try {
      window.localStorage.setItem('dtw_studio_theme', theme);
    } catch { /* ignore */ }
  }, [theme]);

  // While the 1-Time Chrome Extension Setup modal is open, poll every 1.5s so it flips green the instant she loads the extension
  useEffect(() => {
    if (!showChromeSetupModal) return;
    const timer = window.setInterval(async () => {
      try {
        const res = await fetch('/api/extension/status');
        if (!res.ok) return;
        const data: ExtensionStatus = await res.json();
        setExtStatus(data);
        if (data.connected) {
          setChromeSetupMsg('Connected! Your Chrome browser is now linked to DTW Book Publisher — you never have to do this setup again.');
          setNotice({ text: 'Chrome connected! DTW Book Publisher is now linked to your real Chrome window.' });
        }
      } catch { /* ignore */ }
    }, 1500);
    return () => window.clearInterval(timer);
  }, [showChromeSetupModal]);

  async function handleCheckUpdates(manual = false) {
    try {
      const res = await fetch('/api/updates/check');
      if (!res.ok) return;
      const data: AppUpdateInfo = await res.json();
      setUpdateInfo(data);
      if (data.updateAvailable) {
        setShowUpdateModal(true);
      } else if (manual) {
        setNotice({
          text: data.checked
            ? `You are on the latest version (v${data.currentVersion}).`
            : `Could not check for updates right now (${data.error || 'offline'}).`,
        });
      }
    } catch {
      if (manual) {
        setNotice({ text: 'Could not reach update check endpoint.', isError: true });
      }
    }
  }

  async function handleDownloadUpdate(destination: 'downloads' | 'desktop') {
    if (!updateInfo) return;
    setDownloadingUpdate(true);
    setUpdateSavedPath('');
    try {
      const res = await fetch('/api/updates/download', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          destination,
          downloadUrl: updateInfo.downloadUrl,
          version: updateInfo.latestVersion,
        }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setNotice({ text: data.error || 'Could not download update.', isError: true });
        return;
      }
      setUpdateSavedPath(data.savedPath || '');
      setNotice({ text: data.message || `Update saved to ${data.savedPath}` });
    } catch {
      setNotice({ text: 'Update download failed.', isError: true });
    } finally {
      setDownloadingUpdate(false);
    }
  }

  useEffect(() => {
    void handleCheckUpdates(false);
  }, []);

  async function refreshUsbDrives() {
    try {
      const res = await fetch('/api/portable/drives');
      if (!res.ok) return;
      const data = await res.json();
      const drives: RemovableDriveInfo[] = data.drives || [];
      setUsbDrives(drives);
      if (drives.length > 0 && !drives.some((d) => d.rootPath === selectedUsbRoot)) {
        setSelectedUsbRoot(drives[0].rootPath);
      }
    } catch {
      // Ignore transient USB scan error.
    }
  }

  async function handleOpenUsbModal() {
    setUsbStatusMsg('');
    setShowUsbModal(true);
    await refreshUsbDrives();
  }

  async function handleExportToUsb() {
    if (!selectedUsbRoot) return;
    setUsbBusy(true);
    setUsbStatusMsg('');
    try {
      // Auto-save any open unsaved draft edits before writing to her USB drive
      if (draft) {
        await handleSaveDraft();
      }
      const res = await fetch('/api/portable/export', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          targetRoot: selectedUsbRoot,
          theme,
          includeInstaller: includeUsbInstaller,
        }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setUsbStatusMsg(data.error || 'Could not export bookshelf to USB drive.');
        return;
      }
      setUsbStatusMsg(data.message);
      setNotice({ text: data.message });
      await refreshUsbDrives();
    } catch {
      setUsbStatusMsg('Could not reach portable export service.');
    } finally {
      setUsbBusy(false);
    }
  }

  async function handleImportFromUsb() {
    if (!selectedUsbRoot) return;
    setUsbBusy(true);
    setUsbStatusMsg('');
    try {
      const res = await fetch('/api/portable/import', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ sourceRoot: selectedUsbRoot }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setUsbStatusMsg(data.error || 'Could not load bookshelf from USB drive.');
        return;
      }
      if (data.settings?.theme && ['dark', 'gold', 'copper', 'paper'].includes(data.settings.theme)) {
        setTheme(data.settings.theme as StudioTheme);
      }
      setUsbStatusMsg(data.message);
      setNotice({ text: data.message });
      await refreshAll(true);
    } catch {
      setUsbStatusMsg('Could not reach portable import service.');
    } finally {
      setUsbBusy(false);
    }
  }

  async function refreshAll(autoSelectFirst = false) {
    try {
      const [guardRes, projRes, catRes, extRes, salesRes] = await Promise.all([
        fetch('/api/kdp/guard-status'),
        fetch('/api/projects'),
        fetch('/api/gemini/catalog'),
        fetch('/api/extension/status'),
        fetch('/api/kdp/sales'),
      ]);
      if (guardRes.ok) {
        setGuard(await guardRes.json());
      }
      if (projRes.ok) {
        const list: BookProject[] = await projRes.json();
        setProjects(list);
        if (autoSelectFirst && list.length > 0 && !selectedId) {
          openProject(list[0]);
        }
      }
      if (catRes.ok) {
        const catData = await catRes.json();
        if (Array.isArray(catData.items)) {
          setCatalog(catData.items);
        }
      }
      if (extRes.ok) {
        setExtStatus(await extRes.json());
      }
      if (salesRes.ok) {
        const salesData = await salesRes.json();
        if (salesData.latest) {
          setLatestSales(salesData.latest);
        }
      }
    } catch {
      setNotice({
        text: 'Local C# host not detected yet — running in UI preview mode.',
        isError: false,
      });
    }
  }

  useEffect(() => {
    void refreshAll(true);
    const timer = setInterval(() => {
      fetch('/api/extension/status')
        .then((r) => (r.ok ? r.json() : null))
        .then((d) => {
          if (d) setExtStatus(d);
        })
        .catch(() => {});
    }, 4000);
    return () => clearInterval(timer);
  }, []);

  function openProject(project: BookProject) {
    setSelectedId(project.projectId);
    const cloned = structuredClone(project);
    cloned.storyBible = cloned.storyBible ?? [];
    cloned.craftPreferences = cloned.craftPreferences ?? { ...DEFAULT_CRAFT_PREFS };
    cloned.revisionSnapshots = cloned.revisionSnapshots ?? [];
    setDraft(cloned);
    setKeywordsText((project.metadata.keywords ?? []).join(', '));
    setCategoriesText((project.metadata.categories ?? []).join('\n'));
    setNotice(null);
    setManuscriptText('');
    setManuscriptHtml('');
    setAutoSaveState('saved');
    setChapterReview(null);
    lastSavedRef.current = { projectId: cloned.projectId, text: '', html: '' };
    setManuscriptSelection({ start: 0, end: 0, text: '' });
    setAnalysis(null);
    setActiveSectionIdx(null);
    setAutofillProposal(null);
    setUpdatedFieldBadges({});
    setLastScanSummary('');
    setCoverDims(null);
    void checkLocalFile(project.assets.manuscriptPath, setManuscriptInfo);
    void checkLocalFile(project.assets.coverPath, setCoverInfo);
    if (project.assets.manuscriptPath?.trim()) {
      void loadManuscriptContent(project.assets.manuscriptPath.trim(), true, cloned.projectId);
    }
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

  async function loadManuscriptContent(filePath: string, silent = false, projectIdOverride?: string) {
    if (!filePath.trim()) {
      if (!silent) {
        setNotice({
          text: 'Attach a .docx, .rtf, .pdf, .odt, .html, .txt, or .md file first, or start writing directly below.',
        });
      }
      return;
    }
    try {
      const res = await fetch(`/api/manuscript?path=${encodeURIComponent(filePath.trim())}`);
      const data = await res.json();
      if (!res.ok) {
        if (!silent) {
          setNotice({ text: data.error || 'Could not load manuscript into editor.', isError: true });
        }
        return;
      }
      const loadedText = data.content || '';
      const loadedHtml = data.contentHtml || '';
      setManuscriptText(loadedText);
      setManuscriptHtml(loadedHtml);
      lastSavedRef.current = {
        projectId: projectIdOverride || draft?.projectId || selectedId || '',
        text: loadedText,
        html: loadedHtml,
      };
      setAutoSaveState('saved');
      setChapterReview(null);
      setManuscriptSelection({ start: 0, end: 0, text: '' });
      if (loadedText) {
        void analyzeManuscript(loadedText, draft, true);
      }
      if (!silent) {
        setNotice({ text: `Loaded manuscript (${data.wordCount ?? 0} words) with formatting preserved.` });
      }
    } catch {
      if (!silent) setNotice({ text: 'Could not read manuscript from local host.', isError: true });
    }
  }

  async function analyzeManuscript(textOverride?: string, projectOverride?: BookProject | null, silent = false) {
    const content = textOverride ?? manuscriptText;
    if (!content.trim()) {
      if (!silent) setNotice({ text: 'Load or type some manuscript text first to generate blurb & keyword suggestions.' });
      return;
    }
    try {
      const res = await fetch('/api/manuscript/analyze', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ content, project: projectOverride ?? draft }),
      });
      if (res.ok) {
        const result: ManuscriptAnalysisResult = await res.json();
        setAnalysis(result);
        setActiveSectionIdx((prev) =>
          prev !== null && prev < result.sections.length ? prev : null
        );

        // Auto-fill detected Cast & Continuity entries without duplicating existing ones
        const incoming = result.suggestedContinuityEntries ?? [];
        if (incoming.length > 0) {
          setDraft((current) => {
            if (!current) return current;
            const existingNames = new Set((current.storyBible ?? []).map((e) => e.name.toLowerCase()));
            const toAdd = incoming.filter((e) => !existingNames.has(e.name.toLowerCase()));
            if (toAdd.length === 0) return current;
            return {
              ...current,
              storyBible: [...(current.storyBible ?? []), ...toAdd],
            };
          });
        }

        if (!silent) {
          setNotice({
            text: `Analyzed ${result.wordCount.toLocaleString()} words (${result.sections.length} chapter(s), ${incoming.length} Cast & Continuity entries auto-filled, ${result.blurbOptions.length} blurb options ready).`,
          });
        }
      }
    } catch {
      if (!silent) setNotice({ text: 'Could not analyze manuscript.', isError: true });
    }
  }

  const activeSection =
    activeSectionIdx !== null && analysis && activeSectionIdx < analysis.sections.length
      ? analysis.sections[activeSectionIdx]
      : null;

  const displayedEditorText = activeSection
    ? manuscriptText.slice(activeSection.characterOffset, activeSection.endOffset).trimEnd()
    : manuscriptText;

  const displayedRichHtml = useMemo(() => {
    if (!activeSection || !analysis || activeSectionIdx === null) {
      return manuscriptHtml;
    }
    return splitRichHtmlSection(manuscriptHtml, analysis.sections, activeSectionIdx) ?? '';
  }, [activeSection, analysis, activeSectionIdx, manuscriptHtml]);

  const activeChapterKey = activeSection && activeSectionIdx !== null
    ? `ch-${activeSectionIdx + 1}`
    : 'full';

  const activeChapterHeading = activeSection ? activeSection.heading : 'Full Manuscript';

  function handleRichContentChange(nextPlain: string, nextHtml: string) {
    if (!activeSection || !analysis || activeSectionIdx === null) {
      setManuscriptText(nextPlain);
      setManuscriptHtml(nextHtml);
      return;
    }

    handleEditorTextChange(nextPlain);
    const mergedHtml = mergeRichHtmlSection(manuscriptHtml, analysis.sections, activeSectionIdx, nextHtml);
    if (mergedHtml !== null) {
      setManuscriptHtml(mergedHtml);
    } else {
      setManuscriptHtml('');
    }
  }

  // Debounced crash-safe auto-save (2.5s after editing stops)
  useEffect(() => {
    if (!draft) return;
    if (!manuscriptText.trim() && !manuscriptHtml.trim()) return;
    const snap = lastSavedRef.current;
    if (
      snap.projectId === draft.projectId &&
      snap.text === manuscriptText &&
      snap.html === manuscriptHtml
    ) {
      return;
    }

    setAutoSaveState('saving');
    const targetProjectId = draft.projectId;
    const targetPath = draft.assets.manuscriptPath;
    const textToSave = manuscriptText;
    const htmlToSave = manuscriptHtml;

    const timer = window.setTimeout(async () => {
      try {
        const res = await fetch('/api/manuscript/save', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            projectId: targetProjectId,
            filePath: targetPath,
            content: textToSave,
            contentHtml: htmlToSave,
            createSnapshot: false,
          }),
        });
        if (!res.ok) {
          setAutoSaveState('idle');
          return;
        }
        const data = await res.json();
        lastSavedRef.current = { projectId: targetProjectId, text: textToSave, html: htmlToSave };
        setAutoSaveState('saved');
        if (data.filePath && data.filePath !== targetPath) {
          setDraft((curr) => {
            if (!curr || curr.projectId !== targetProjectId) return curr;
            const nextDraft = { ...curr, assets: { ...curr.assets, manuscriptPath: data.filePath } };
            void fetch(`/api/projects/${encodeURIComponent(targetProjectId)}`, {
              method: 'PUT',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify(nextDraft),
            }).catch(() => {});
            return nextDraft;
          });
          void checkLocalFile(data.filePath, setManuscriptInfo);
        }
      } catch {
        setAutoSaveState('idle');
      }
    }, 2500);

    return () => window.clearTimeout(timer);
  }, [draft?.projectId, manuscriptText, manuscriptHtml]);

  function handleEditorTextChange(nextSlice: string) {
    if (!activeSection || !analysis || activeSectionIdx === null) {
      setManuscriptText(nextSlice);
      return;
    }

    const before = manuscriptText.slice(0, activeSection.characterOffset);
    const after = manuscriptText.slice(activeSection.endOffset);
    const trailingBreak = after.length > 0 ? '\n\n' : '';
    const updatedFull = before + nextSlice.trimEnd() + trailingBreak + after.trimStart();
    const delta = updatedFull.length - manuscriptText.length;
    setManuscriptText(updatedFull);

    // Keep detected section ranges synchronized smoothly as the author types
    const nextSections = analysis.sections.map((sec, idx) => {
      if (idx < activeSectionIdx) return sec;
      if (idx === activeSectionIdx) {
        const nextEnd = Math.max(sec.characterOffset, sec.endOffset + delta);
        const words = nextSlice.trim() ? nextSlice.trim().split(/\s+/).length : 0;
        return { ...sec, endOffset: nextEnd, wordCount: words };
      }
      return {
        ...sec,
        characterOffset: Math.max(0, sec.characterOffset + delta),
        endOffset: Math.max(0, sec.endOffset + delta),
      };
    });
    setAnalysis({ ...analysis, sections: nextSections });
  }

  async function handleSendActiveChapterToGemini() {
    if (!draft) return;
    const chapterBody = displayedEditorText.trim();
    if (!chapterBody) {
      setNotice({ text: 'No chapter text loaded to send to Gemini.', isError: true });
      return;
    }
    setBusy(true);
    setNotice(null);
    try {
      const res = await fetch('/api/gemini/inline-assist', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          mode: 'continuity',
          selectedText: chapterBody.slice(0, 6500),
          project: draft,
          surroundingContext: activeSection ? `Full section: ${activeSection.heading}` : 'Full manuscript excerpt',
        }),
      });
      const data = await res.json();
      if (data.renderedPrompt && navigator.clipboard) {
        await navigator.clipboard.writeText(data.renderedPrompt).catch(() => {});
      }
      setNotice({
        text: data.message || `Sent ${activeSection?.heading || 'chapter'} to Gemini Partner.`,
        isError: !res.ok || data.succeeded === false,
      });
    } catch {
      setNotice({ text: 'Could not reach Gemini Partner.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  function insertSectionIntoManuscript(
    kind: 'chapter' | 'scene' | 'prologue' | 'epilogue' | 'note' | 'titlepage' | 'copyright' | 'dedication' | 'about'
  ) {
    const nextChapterNum = (analysis?.sections.length ?? 0) + 1;
    const bookTitle = draft?.metadata.title?.trim() || 'Untitled Book';
    const bookSub = draft?.metadata.subtitle?.trim() || '';
    const authorName = `${draft?.metadata.authorFirstName || ''} ${draft?.metadata.authorLastName || ''}`.trim() || 'Author Name';
    const year = new Date().getFullYear();

    const snippet =
      kind === 'chapter'
        ? `\n\nChapter ${nextChapterNum}\n\n`
        : kind === 'scene'
          ? `\n\n* * *\n\n`
          : kind === 'prologue'
            ? `Prologue\n\n`
            : kind === 'epilogue'
              ? `\n\nEpilogue\n\n`
              : kind === 'titlepage'
                ? `${bookTitle}${bookSub ? `\n${bookSub}` : ''}\n\nby ${authorName}\n\n`
                : kind === 'copyright'
                  ? `Copyright © ${year} ${authorName}\n\nAll rights reserved. No part of this publication may be reproduced, distributed, or transmitted in any form without the prior written permission of the publisher.\n\nThis is a work of fiction. Names, characters, places, and incidents are either the product of the author's imagination or used fictitiously.\n\n`
                  : kind === 'dedication'
                    ? `Dedication\n\nFor those who read late into the night.\n\n`
                    : kind === 'about'
                      ? `\n\nAbout the Author\n\n${authorName} writes stories filled with heart, atmosphere, and memorable characters.\n\n`
                      : `\n\nAuthor's Note\n\n`;

    const htmlSnippet =
      kind === 'chapter'
        ? `<h1>Chapter ${nextChapterNum}</h1><p><br/></p>`
        : kind === 'scene'
          ? `<hr class="scene-break"/><p><br/></p>`
          : kind === 'prologue'
            ? `<h1>Prologue</h1><p><br/></p>`
            : kind === 'epilogue'
              ? `<h1>Epilogue</h1><p><br/></p>`
              : kind === 'titlepage'
                ? `<h1 style="text-align:center">${bookTitle}</h1>${bookSub ? `<h2 style="text-align:center">${bookSub}</h2>` : ''}<p style="text-align:center">by ${authorName}</p><div class="page-break" data-page-break="true"></div>`
                : kind === 'copyright'
                  ? `<p>Copyright © ${year} ${authorName}</p><p>All rights reserved. No part of this publication may be reproduced, distributed, or transmitted in any form without the prior written permission of the publisher.</p><p>This is a work of fiction. Names, characters, places, and incidents are either the product of the author's imagination or used fictitiously.</p><div class="page-break" data-page-break="true"></div>`
                  : kind === 'dedication'
                    ? `<h2 style="text-align:center">Dedication</h2><p style="text-align:center"><em>For those who read late into the night.</em></p><div class="page-break" data-page-break="true"></div>`
                    : kind === 'about'
                      ? `<div class="page-break" data-page-break="true"></div><h1>About the Author</h1><p>${authorName} writes stories filled with heart, atmosphere, and memorable characters.</p>`
                      : `<h2>Author's Note</h2><p><br/></p>`;

    const isFrontMatter = kind === 'prologue' || kind === 'titlepage' || kind === 'copyright' || kind === 'dedication';
    const isBackMatter = kind === 'epilogue' || kind === 'note' || kind === 'about';
    const pos = isFrontMatter
      ? 0
      : isBackMatter
        ? manuscriptText.length
        : manuscriptSelection.end > 0
          ? manuscriptSelection.end
          : manuscriptText.length;

    const updated = manuscriptText.slice(0, pos) + snippet + manuscriptText.slice(pos);
    setManuscriptText(updated);
    if (manuscriptHtml.trim()) {
      setManuscriptHtml(isFrontMatter ? `${htmlSnippet}\n${manuscriptHtml}` : `${manuscriptHtml}\n${htmlSnippet}`);
    }
    void analyzeManuscript(updated, draft, true);
    setNotice({ text: `Inserted ${kind} template into your draft (auto-saving locally).` });
  }

  async function handleRunPreflight() {
    if (!draft) return;
    try {
      const res = await fetch('/api/kdp/preflight', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ project: draft, wordCount: manuscriptWordCount }),
      });
      if (!res.ok) return;
      const report: KdpPreflightReport = await res.json();
      setPreflightReport(report);
    } catch {
      // Ignore transient preflight error.
    }
  }

  async function handleExportEpub() {
    if (!draft) return;
    if (!manuscriptText.trim()) {
      setNotice({ text: 'Load or write your manuscript first before exporting EPUB.', isError: true });
      return;
    }
    setBusy(true);
    try {
      const res = await fetch('/api/manuscript/export-epub', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          project: draft,
          content: manuscriptText,
          contentHtml: manuscriptHtml,
          theme: epubTheme,
        }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setNotice({ text: data.error || 'Could not export EPUB.', isError: true });
        return;
      }
      setNotice({ text: data.message });
    } catch {
      setNotice({ text: 'EPUB export request failed.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleExportRichFormat(
    endpoint: '/api/manuscript/export-rtf' | '/api/manuscript/export-pdf' | '/api/manuscript/export-html' | '/api/manuscript/export-md',
    label: string
  ) {
    if (!draft) return;
    if (!manuscriptText.trim()) {
      setNotice({ text: `Load or write your manuscript first before exporting ${label}.`, isError: true });
      return;
    }
    setBusy(true);
    try {
      const res = await fetch(endpoint, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          project: draft,
          content: manuscriptText,
          contentHtml: manuscriptHtml,
        }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setNotice({ text: data.error || `Could not export ${label}.`, isError: true });
        return;
      }
      setNotice({ text: data.message || `Exported ${label} to ${data.outputPath}` });
    } catch {
      setNotice({ text: `${label} export request failed.`, isError: true });
    } finally {
      setBusy(false);
    }
  }

  function handleUpdateCraftPreferences(next: AuthorCraftMemory) {
    if (!draft) return;
    const updatedDraft: BookProject = { ...draft, craftPreferences: next };
    setDraft(updatedDraft);
    void fetch(`/api/projects/${encodeURIComponent(updatedDraft.projectId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(updatedDraft),
    }).catch(() => {});
  }

  async function handleReviewChapter(provider: string, forceRefresh: boolean) {
    if (!draft) return;
    const body = displayedEditorText.trim();
    if (!body) {
      setNotice({ text: 'Write or load manuscript text before running a chapter check.', isError: true });
      return;
    }
    setBusy(true);
    setNotice({
      text: forceRefresh
        ? `Requesting fresh editorial suggestion cards for ${activeChapterHeading}...`
        : `Checking ${activeChapterHeading} (uses instant SHA-256 cache if unchanged)...`,
    });
    try {
      const res = await fetch('/api/editorial/review-chapter', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          project: draft,
          chapterKey: activeChapterKey,
          chapterHeading: activeChapterHeading,
          chapterText: body,
          provider,
          forceRefresh,
        }),
      });
      const data = await res.json();
      setChapterReview({
        fromCache: Boolean(data.fromCache),
        chapterKey: data.chapterKey || activeChapterKey,
        sectionSha256: data.sectionSha256 || '',
        verdict: data.verdict || 'SUGGESTIONS',
        provider: data.provider || provider,
        message: data.message || 'Editorial review finished.',
        patchOps: Array.isArray(data.patchOps) ? data.patchOps : [],
      });
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: data.fromCache ? 'ShaCacheHit' : 'EditorialCards',
          message: data.message || `Reviewed ${activeChapterHeading}`,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({ text: data.message || 'Editorial review complete.', isError: data.succeeded === false });
    } catch {
      setNotice({ text: 'Could not reach chapter editorial review service.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleApplyPatchOp(op: EditorialPatchOp) {
    if (!draft || !chapterReview) return;
    setBusy(true);
    try {
      const res = await fetch('/api/editorial/apply-patch', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          projectId: draft.projectId,
          chapterKey: chapterReview.chapterKey,
          chapterHeading: activeChapterHeading,
          sectionSha256: chapterReview.sectionSha256,
          patchOpId: op.id,
          chapterText: displayedEditorText,
          chapterHtml: displayedRichHtml,
          op,
        }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setNotice({ text: data.error || 'Could not apply suggestion cleanly — wording left untouched.', isError: true });
        return;
      }
      handleRichContentChange(data.updatedText || displayedEditorText, data.updatedHtml || '');
      if (data.snapshot) {
        setDraft((curr) =>
          curr
            ? { ...curr, revisionSnapshots: [data.snapshot, ...(curr.revisionSnapshots ?? [])].slice(0, 60) }
            : curr
        );
      }
      setChapterReview((curr) =>
        curr
          ? {
              ...curr,
              patchOps: curr.patchOps.map((o) => (o.id === op.id ? { ...o, status: 'applied' } : o)),
            }
          : curr
      );
      setNotice({ text: data.message || 'Applied suggestion cleanly (previous version archived in History).' });
    } catch {
      setNotice({ text: 'Could not reach patch apply endpoint.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleDismissPatchOp(op: EditorialPatchOp) {
    if (!draft || !chapterReview) return;
    setChapterReview((curr) =>
      curr
        ? {
            ...curr,
            patchOps: curr.patchOps.map((o) => (o.id === op.id ? { ...o, status: 'dismissed' } : o)),
          }
        : curr
    );
    await fetch('/api/editorial/dismiss-patch', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        projectId: draft.projectId,
        chapterKey: chapterReview.chapterKey,
        sectionSha256: chapterReview.sectionSha256,
        patchOpId: op.id,
      }),
    }).catch(() => {});
    setNotice({ text: 'Kept your original wording.' });
  }

  async function handleCreateSnapshot(note: string, silent = false) {
    if (!draft) return;
    try {
      const res = await fetch('/api/revisions/snapshot', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          projectId: draft.projectId,
          chapterHeading: activeChapterHeading,
          note,
          content: displayedEditorText,
          contentHtml: displayedRichHtml,
        }),
      });
      if (!res.ok) return;
      const data = await res.json();
      if (Array.isArray(data.snapshots)) {
        setDraft((curr) => (curr ? { ...curr, revisionSnapshots: data.snapshots } : curr));
      }
      if (!silent) {
        setNotice({ text: `Saved local snapshot "${note}" to Revision History.` });
      }
    } catch {
      if (!silent) setNotice({ text: 'Could not save snapshot.', isError: true });
    }
  }

  async function handleRestoreSnapshot(snapshotId: string) {
    if (!draft) return;
    setBusy(true);
    try {
      const res = await fetch('/api/revisions/restore', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ projectId: draft.projectId, snapshotId }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok || !data.snapshot) {
        setNotice({ text: data.error || 'Could not restore snapshot.', isError: true });
        return;
      }
      const snap: ChapterRevisionSnapshot = data.snapshot;
      if (!activeSection || snap.chapterHeading === 'Full Manuscript') {
        setActiveSectionIdx(null);
        setManuscriptText(snap.content || '');
        setManuscriptHtml(snap.contentHtml || '');
      } else {
        handleRichContentChange(snap.content || '', snap.contentHtml || '');
      }
      setNotice({ text: `Restored "${snap.chapterHeading}" snapshot (${snap.note}).` });
    } catch {
      setNotice({ text: 'Could not reach revision restore service.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleWarmupSession(mode: 'write-1tab' | 'publish-2tab' | 'studio-3tab') {
    if (!draft) return;
    setBusy(true);
    setNotice(null);
    try {
      const res = await fetch('/api/session/warmup', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ mode, project: draft }),
      });
      const data = await res.json();
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'SessionWarmup',
          message: data.summary || `Warmed up browser session (${mode}).`,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({
        text: data.summary || 'Browser session warmed up inside one unified window.',
        isError: !res.ok || data.succeeded === false,
      });
    } catch {
      setNotice({ text: 'Could not warm up browser session.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function applyResolvedFieldsToDraft(
    baseDraft: BookProject,
    incoming: {
      title?: string;
      subtitle?: string;
      authorFirstName?: string;
      authorLastName?: string;
      blurbHtml?: string;
      keywords?: string[];
      categories?: string[];
      storyBibleEntries?: StoryBibleEntry[];
      unstructuredFallbackUsed?: boolean;
    },
    source: 'local' | 'ai',
    overwriteExisting = false
  ): Promise<{ updatedDraft: BookProject; updatedFields: string[]; preservedLocked: string[] }> {
    const updatedFields: string[] = [];
    const preservedLocked: string[] = [];
    const nextBadges: Record<string, 'local' | 'ai' | 'preset'> = { ...updatedFieldBadges };

    const locked = (key: string) => !overwriteExisting && isFieldUserLocked(baseDraft, key);

    let nextTitle = baseDraft.metadata.title;
    if (incoming.title?.trim()) {
      if (locked('title')) {
        preservedLocked.push('Title');
      } else if (overwriteExisting || isPlaceholderBookTitle(baseDraft.metadata.title)) {
        nextTitle = incoming.title.trim();
        const isPreset = isPresetPlaceholder(nextTitle);
        updatedFields.push(isPreset ? 'Title (Preset)' : 'Title');
        nextBadges.title = isPreset ? 'preset' : source;
      }
    }

    let nextSubtitle = baseDraft.metadata.subtitle;
    if (incoming.subtitle?.trim()) {
      if (locked('subtitle')) {
        preservedLocked.push('Subtitle');
      } else if (overwriteExisting || !baseDraft.metadata.subtitle.trim() || isPresetPlaceholder(baseDraft.metadata.subtitle)) {
        nextSubtitle = incoming.subtitle.trim();
        updatedFields.push('Subtitle');
        nextBadges.subtitle = isPresetPlaceholder(nextSubtitle) ? 'preset' : source;
      }
    }

    let nextAuthorFirst = baseDraft.metadata.authorFirstName;
    if (incoming.authorFirstName?.trim()) {
      if (locked('authorFirstName')) {
        preservedLocked.push('Author First Name');
      } else if (overwriteExisting || !baseDraft.metadata.authorFirstName.trim() || isPresetPlaceholder(baseDraft.metadata.authorFirstName)) {
        nextAuthorFirst = incoming.authorFirstName.trim();
        const isPreset = isPresetPlaceholder(nextAuthorFirst);
        updatedFields.push(isPreset ? 'Author First (Preset)' : 'Author First Name');
        nextBadges.authorFirst = isPreset ? 'preset' : source;
      }
    }

    let nextAuthorLast = baseDraft.metadata.authorLastName;
    if (incoming.authorLastName?.trim()) {
      if (locked('authorLastName')) {
        preservedLocked.push('Author Last Name');
      } else if (overwriteExisting || !baseDraft.metadata.authorLastName.trim() || isPresetPlaceholder(baseDraft.metadata.authorLastName)) {
        nextAuthorLast = incoming.authorLastName.trim();
        const isPreset = isPresetPlaceholder(nextAuthorLast);
        updatedFields.push(isPreset ? 'Author Last (Preset)' : 'Author Last Name');
        nextBadges.authorLast = isPreset ? 'preset' : source;
      }
    }

    let nextBlurb = baseDraft.metadata.descriptionHtml;
    if (incoming.blurbHtml?.trim()) {
      if (locked('descriptionHtml')) {
        preservedLocked.push('Blurb');
      } else if (overwriteExisting || !baseDraft.metadata.descriptionHtml.trim() || isPresetPlaceholder(baseDraft.metadata.descriptionHtml)) {
        nextBlurb = incoming.blurbHtml.trim();
        updatedFields.push('Blurb');
        nextBadges.blurb = source;
      }
    }

    const incomingKw = (incoming.keywords || []).map((k) => k.trim()).filter(Boolean).slice(0, 7);
    let nextKeywords = baseDraft.metadata.keywords ?? [];
    if (incomingKw.length > 0) {
      if (locked('keywords')) {
        preservedLocked.push('Keywords');
      } else if (overwriteExisting || nextKeywords.length === 0) {
        nextKeywords = incomingKw;
        updatedFields.push(`Keywords (${incomingKw.length})`);
        nextBadges.keywords = source;
      }
    }

    const incomingCats = (incoming.categories || []).map((c) => c.trim()).filter(Boolean).slice(0, 3);
    let nextCategories = baseDraft.metadata.categories ?? [];
    if (incomingCats.length > 0) {
      if (locked('categories')) {
        preservedLocked.push('Categories');
      } else if (overwriteExisting || nextCategories.length === 0) {
        nextCategories = incomingCats;
        updatedFields.push(`Categories (${incomingCats.length})`);
        nextBadges.categories = source;
      }
    }

    const existingNames = new Set((baseDraft.storyBible ?? []).map((e) => e.name.toLowerCase()));
    const newBible = (incoming.storyBibleEntries ?? []).filter(
      (e) => e.name?.trim() && !existingNames.has(e.name.toLowerCase())
    );
    const mergedBible = [...(baseDraft.storyBible ?? []), ...newBible];
    if (newBible.length > 0) {
      updatedFields.push(`Cast & Continuity (+${newBible.length})`);
    }

    const updatedDraft: BookProject = {
      ...baseDraft,
      metadata: {
        ...baseDraft.metadata,
        title: nextTitle,
        subtitle: nextSubtitle,
        authorFirstName: nextAuthorFirst,
        authorLastName: nextAuthorLast,
        descriptionHtml: nextBlurb,
        keywords: nextKeywords,
        categories: nextCategories,
      },
      storyBible: mergedBible,
      unstructuredFallbackActive:
        incoming.unstructuredFallbackUsed ?? baseDraft.unstructuredFallbackActive ?? false,
    };

    setDraft(updatedDraft);
    setKeywordsText(nextKeywords.join(', '));
    setCategoriesText(nextCategories.join('\n'));
    setUpdatedFieldBadges(nextBadges);

    await fetch(`/api/projects/${encodeURIComponent(updatedDraft.projectId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(updatedDraft),
    }).catch(() => {});

    return { updatedDraft, updatedFields, preservedLocked };
  }

  async function handleSaveCustomChapterHeading(sectionIdx: number, nextHeading: string) {
    if (!draft || !analysis) return;
    const trimmed = nextHeading.trim();
    if (!trimmed) return;
    const nextCustom = {
      ...(draft.customChapterHeadings ?? {}),
      [String(sectionIdx)]: trimmed,
    };
    const nextDraft: BookProject = {
      ...draft,
      customChapterHeadings: nextCustom,
    };
    setDraft(nextDraft);
    setAnalysis({
      ...analysis,
      sections: analysis.sections.map((s, i) => (i === sectionIdx ? { ...s, heading: trimmed } : s)),
    });
    setChapterRenameInput('');
    await fetch(`/api/projects/${encodeURIComponent(nextDraft.projectId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(nextDraft),
    }).catch(() => {});
    setNotice({ text: `Locked chapter ${sectionIdx + 1} heading as "${trimmed}" (preserved across future scans).` });
  }

  async function handleLocalScanAutofill(projectOverride?: BookProject | null, triggeredByAttach = false) {
    const activeDraft = projectOverride ?? draft;
    if (!activeDraft) return;
    if (!manuscriptText.trim() && !activeDraft.assets.manuscriptPath.trim()) {
      setNotice({
        text: 'Attach a manuscript (.doc, .docx, .rtf, .pdf, .odt, .epub, .html, .md, or .txt) or type text in Tab 2 first.',
        isError: true,
      });
      return;
    }

    setBusy(true);
    setNotice({
      text: 'Scanning manuscript locally offline (extracting chapters, title, author, blurb, keywords & cast)...',
    });

    try {
      const res = await fetch('/api/manuscript/local-autofill', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          project: activeDraft,
          manuscriptText: triggeredByAttach ? '' : manuscriptText,
          manuscriptHtml: triggeredByAttach ? '' : manuscriptHtml,
        }),
      });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setNotice({
          text: data.error || 'Could not scan manuscript locally.',
          isError: true,
        });
        return;
      }

      const scannedText = data.manuscriptText || manuscriptText;
      const scannedHtml = data.manuscriptHtml || manuscriptHtml;
      setManuscriptText(scannedText);
      setManuscriptHtml(scannedHtml);
      lastSavedRef.current = {
        projectId: activeDraft.projectId,
        text: scannedText,
        html: scannedHtml,
      };
      setAutoSaveState('saved');

      const scanAnalysis: ManuscriptAnalysisResult = data.analysis;
      setAnalysis(scanAnalysis);
      setActiveSectionIdx((prev) =>
        prev !== null && prev < scanAnalysis.sections.length ? prev : null
      );

      const { updatedFields, preservedLocked } = await applyResolvedFieldsToDraft(
        activeDraft,
        {
          title: data.suggestedTitle,
          subtitle: data.suggestedSubtitle,
          authorFirstName: data.suggestedAuthorFirstName,
          authorLastName: data.suggestedAuthorLastName,
          blurbHtml: data.blurbOptions?.[0]?.blurbHtml,
          keywords: data.suggestedKeywords,
          categories: data.suggestedCategories,
          storyBibleEntries: data.storyBibleEntries,
          unstructuredFallbackUsed: Boolean(data.unstructuredFallbackUsed),
        },
        'local',
        false
      );

      await refreshAll();

      const chapterCount = scanAnalysis.sections?.length ?? 0;
      const populatedSummary =
        updatedFields.length > 0
          ? `Populated: ${updatedFields.join(', ')}.`
          : 'Chapters and audit updated cleanly.';
      const lockNote =
        preservedLocked.length > 0
          ? ` Preserved your manual overrides: ${preservedLocked.join(', ')}.`
          : '';
      const fallbackNote = data.unstructuredFallbackUsed
        ? ' Unstructured draft absorbed into editable [CHANGE ME] presets — zero errors.'
        : '';
      const formatTag = data.format ? `.${data.format}` : 'manuscript';
      const summary = `Local scan read ${formatTag} (${(data.wordCount ?? 0).toLocaleString()} words, ${chapterCount} section${chapterCount === 1 ? '' : 's'}). ${populatedSummary}${lockNote}${fallbackNote}`;

      setLastScanSummary(summary);
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'LocalScan',
          message: summary,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({ text: summary });
    } catch {
      setNotice({ text: 'Could not reach local manuscript scanner.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleAutoFillWithGemini() {
    if (!draft) return;
    if (!manuscriptText.trim() && !draft.assets.manuscriptPath.trim()) {
      setNotice({
        text: 'Attach a manuscript (.doc, .docx, .pdf, .rtf, .txt, etc.) or type text first so your AI Partner can read it.',
        isError: true,
      });
      return;
    }

    setBusy(true);
    setNotice({
      text: 'Sending manuscript excerpts to your logged-in Chrome AI Partner (Gemini / ChatGPT / Claude) to enhance blurb, categories & unresolved fields...',
    });
    try {
      const res = await fetch('/api/gemini/autofill-from-manuscript', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ project: draft, manuscriptText }),
      });
      const proposal: GeminiAutofillProposal = await res.json();
      if (!res.ok || !proposal.succeeded) {
        setNotice({
          text: proposal.message || 'AI Partner enhancement failed — check your attached file or Chrome connection.',
          isError: true,
        });
        return;
      }

      // Immediately bind captured AI values into empty/placeholder UI boxes so form fields visibly update right away!
      const sourceTag: 'ai' | 'local' = proposal.capturedFromGemini ? 'ai' : 'local';
      const { updatedDraft, updatedFields } = await applyResolvedFieldsToDraft(
        draft,
        {
          title: proposal.suggestedTitle,
          subtitle: proposal.suggestedSubtitle,
          authorFirstName: proposal.suggestedAuthorFirstName,
          authorLastName: proposal.suggestedAuthorLastName,
          blurbHtml: proposal.blurbOptions?.[0]?.blurbHtml,
          keywords: proposal.suggestedKeywords,
          categories: proposal.suggestedCategories,
          storyBibleEntries: proposal.storyBibleEntries,
        },
        sourceTag,
        false
      );

      setAutofillProposal(proposal);
      setEditedProposalTitle(proposal.suggestedTitle || updatedDraft.metadata.title || '');
      setEditedProposalSubtitle(proposal.suggestedSubtitle || updatedDraft.metadata.subtitle || '');
      setEditedProposalAuthorFirst(proposal.suggestedAuthorFirstName || updatedDraft.metadata.authorFirstName || '');
      setEditedProposalAuthorLast(proposal.suggestedAuthorLastName || updatedDraft.metadata.authorLastName || '');
      setEditedProposalBlurb(proposal.blurbOptions?.[0]?.blurbHtml || updatedDraft.metadata.descriptionHtml || '');
      setEditedProposalKeywords((proposal.suggestedKeywords || []).join(', '));
      setEditedProposalCategories((proposal.suggestedCategories || []).join('\n'));
      const initialChecks: Record<string, boolean> = {};
      for (const entry of proposal.storyBibleEntries || []) {
        initialChecks[entry.id] = true;
      }
      setSelectedBibleIds(initialChecks);

      await refreshAll();

      const appliedNote =
        updatedFields.length > 0
          ? ` Immediately populated: ${updatedFields.join(', ')}. Pick another blurb style or tweak any value below.`
          : ' Review or replace your existing fields using the AI options panel below.';
      const msg = `${proposal.message}${appliedNote}`;
      setLastScanSummary(msg);

      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: proposal.capturedFromGemini ? 'AiPartnerCapture' : 'LocalFallback',
          message: msg,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({ text: msg, isError: !proposal.succeeded });

      window.setTimeout(() => {
        proposalCardRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' });
      }, 80);
    } catch {
      setNotice({ text: 'Could not reach AI Partner enhancement service.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleApplyAutofillProposal() {
    if (!draft || !autofillProposal) return;

    const chosenBible = (autofillProposal.storyBibleEntries || []).filter(
      (e) => selectedBibleIds[e.id] !== false
    );

    const { updatedFields } = await applyResolvedFieldsToDraft(
      draft,
      {
        title: editedProposalTitle.trim(),
        subtitle: editedProposalSubtitle.trim(),
        authorFirstName: editedProposalAuthorFirst.trim(),
        authorLastName: editedProposalAuthorLast.trim(),
        blurbHtml: editedProposalBlurb.trim(),
        keywords: editedProposalKeywords
          .split(',')
          .map((k) => k.trim())
          .filter(Boolean)
          .slice(0, 7),
        categories: editedProposalCategories
          .split('\n')
          .map((c) => c.trim())
          .filter(Boolean)
          .slice(0, 3),
        storyBibleEntries: chosenBible,
      },
      autofillProposal.capturedFromGemini ? 'ai' : 'local',
      true
    );

    setAutofillProposal(null);
    await refreshAll();
    setNotice({
      text: `Updated and saved: ${updatedFields.join(', ') || 'book details'}.`,
    });
  }

  async function handleCaptureCoverFromGemini(captureExistingOnly: boolean, customPrompt?: string) {
    if (!draft) return;
    setBusy(true);
    setNotice({
      text: captureExistingOnly
        ? 'Capturing latest generated image from your open Gemini tab...'
        : 'Sending cover art prompt to Gemini and waiting to auto-capture the generated image...',
    });
    try {
      const res = await fetch('/api/gemini/capture-cover', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          project: draft,
          prompt: customPrompt || '',
          captureExistingOnly,
        }),
      });
      const data = await res.json();
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'CoverCapture',
          message: data.message || 'Gemini cover capture finished.',
          isGuardEvent: false,
        },
        ...prev,
      ]);
      if (data.succeeded && data.savedCoverPath) {
        setCoverDims(null);
        const updatedDraft: BookProject = {
          ...draft,
          assets: { ...draft.assets, coverPath: data.savedCoverPath },
        };
        setDraft(updatedDraft);
        void checkLocalFile(data.savedCoverPath, setCoverInfo);
        await refreshAll();
        setNotice({ text: data.message });
      } else {
        setNotice({ text: data.message || 'Could not capture cover from Gemini.', isError: true });
      }
    } catch {
      setNotice({ text: 'Could not reach Gemini Cover Capture service.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleConnectChromeHelper() {
    setChromeSetupMsg('');
    setShowChromeSetupModal(true);
    try {
      const statusRes = await fetch('/api/extension/status');
      if (statusRes.ok) {
        setExtStatus(await statusRes.json());
      }
      await fetch('/api/extension/copy-path', { method: 'POST' }).catch(() => {});
    } catch { /* ignore */ }
  }

  async function handleLaunchChromeExtensionsTab() {
    try {
      const res = await fetch('/api/extension/install-helper', { method: 'POST' });
      const data = await res.json();
      if (data.extensionFolder && navigator.clipboard) {
        await navigator.clipboard.writeText(data.extensionFolder).catch(() => {});
      }
      setChromeSetupMsg(
        data.message || 'Opened chrome://extensions in Chrome and copied the extension folder path to your clipboard.'
      );
    } catch {
      setChromeSetupMsg('Could not open Chrome automatically — open chrome://extensions in Chrome yourself and paste the copied folder path.');
    }
  }

  async function handleCopyExtensionPath() {
    try {
      const res = await fetch('/api/extension/copy-path', { method: 'POST' });
      const data = await res.json();
      const folder = data.extensionFolder || extStatus.extensionFolder;
      if (folder && navigator.clipboard) {
        await navigator.clipboard.writeText(folder).catch(() => {});
      }
      setChromeSetupMsg(`Copied folder path to clipboard: ${folder}`);
    } catch {
      setChromeSetupMsg('Copy the path shown in the box below.');
    }
  }

  async function handleOpenExtensionFolder() {
    try {
      const res = await fetch('/api/extension/open-folder', { method: 'POST' });
      const data = await res.json();
      setChromeSetupMsg(data.message || 'Opened extension folder in File Explorer.');
    } catch {
      setChromeSetupMsg('Could not open File Explorer.');
    }
  }

  async function handleCaptureKdpSales() {
    setBusy(true);
    setNotice({ text: 'Capturing live KDP sales & royalty figures from your logged-in Chrome KDP Reports tab...' });
    try {
      const res = await fetch('/api/kdp/sales/capture', { method: 'POST' });
      const data = await res.json();
      if (!res.ok || !data.ok) {
        setNotice({ text: data.error || 'Could not capture KDP sales.', isError: true });
        return;
      }
      setLatestSales(data.snapshot);
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'KdpSales',
          message: data.snapshot.summary,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({ text: data.snapshot.summary });
    } catch {
      setNotice({ text: 'Could not reach KDP Sales capture endpoint.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleImportKdpSalesCsv() {
    setBusy(true);
    try {
      const res = await fetch('/api/kdp/sales/import-csv', { method: 'POST' });
      const data = await res.json();
      if (data.cancelled) return;
      if (!res.ok || !data.ok) {
        setNotice({ text: data.error || 'Could not import KDP CSV.', isError: true });
        return;
      }
      setLatestSales(data.snapshot);
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'KdpSalesCsv',
          message: data.snapshot.summary,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({ text: data.snapshot.summary });
    } catch {
      setNotice({ text: 'Could not reach KDP CSV import endpoint.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  function handleWindowAction(action: 'drag' | 'minimize' | 'maximize' | 'close') {
    void fetch(`/api/window/${action}`, { method: 'POST' }).catch(() => {});
  }

  async function handleFinalEditorialPass() {
    if (!draft) return;
    setBusy(true);
    setNotice(null);
    try {
      const res = await fetch('/api/gemini/final-editorial-pass', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ project: draft, manuscriptText }),
      });
      const data = await res.json();
      if (data.renderedPrompt && navigator.clipboard) {
        await navigator.clipboard.writeText(data.renderedPrompt).catch(() => {});
      }
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'FinalEditorialPass',
          message: data.message || 'Sent Final Editorial Pass to Gemini Editor tab.',
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({
        text: data.message || 'Final Editorial Pass sent to Gemini Editor. Review feedback, then mark pass complete.',
        isError: !res.ok || data.succeeded === false,
      });
    } catch {
      setNotice({ text: 'Could not reach Gemini Editor for final pass.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handleSaveManuscript() {
    if (!draft) return;
    setBusy(true);
    setNotice(null);
    try {
      const prevSnap = lastSavedRef.current;
      const res = await fetch('/api/manuscript/save', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          projectId: draft.projectId,
          filePath: draft.assets.manuscriptPath,
          content: manuscriptText,
          contentHtml: manuscriptHtml,
          createSnapshot: Boolean(prevSnap.text && prevSnap.text !== manuscriptText),
          chapterHeading: activeChapterHeading,
          previousContent: prevSnap.text,
          previousContentHtml: prevSnap.html,
        }),
      });
      const data = await res.json();
      if (!res.ok) {
        setNotice({ text: data.error || 'Could not save manuscript.', isError: true });
        return;
      }
      lastSavedRef.current = { projectId: draft.projectId, text: manuscriptText, html: manuscriptHtml };
      setAutoSaveState('saved');
      const updatedDraft: BookProject = {
        ...draft,
        assets: { ...draft.assets, manuscriptPath: data.filePath },
      };
      setDraft(updatedDraft);
      void checkLocalFile(data.filePath, setManuscriptInfo);
      await fetch(`/api/projects/${encodeURIComponent(updatedDraft.projectId)}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(updatedDraft),
      }).catch(() => {});
      // Refresh project revision snapshots quietly if a snapshot was archived
      fetch(`/api/projects/${encodeURIComponent(updatedDraft.projectId)}`)
        .then((r) => (r.ok ? r.json() : null))
        .then((fresh) => {
          if (fresh?.revisionSnapshots) {
            setDraft((curr) => (curr && curr.projectId === fresh.projectId ? { ...curr, revisionSnapshots: fresh.revisionSnapshots } : curr));
          }
        })
        .catch(() => {});
      setNotice({ text: `Saved manuscript (${data.wordCount ?? 0} words) to ${data.filePath}` });
    } catch {
      setNotice({ text: 'Local host unavailable while saving manuscript.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  function handleRichSelectionChange(selectedText: string) {
    const trimmed = selectedText || '';
    if (!trimmed) {
      setManuscriptSelection({ start: 0, end: 0, text: '' });
      return;
    }
    const idx = displayedEditorText.indexOf(trimmed);
    setManuscriptSelection({
      start: idx >= 0 ? idx : 0,
      end: idx >= 0 ? idx + trimmed.length : trimmed.length,
      text: trimmed,
    });
  }

  async function handleInlineAssist(mode: 'rewrite' | 'continuity' | 'flow') {
    if (!draft) return;
    const selected = manuscriptSelection.text.trim();
    if (!selected) {
      setNotice({
        text: 'Highlight a sentence or paragraph in the manuscript editor first.',
        isError: true,
      });
      return;
    }

    const ctxStart = Math.max(0, manuscriptSelection.start - 400);
    const ctxEnd = Math.min(manuscriptText.length, manuscriptSelection.end + 400);
    const surrounding = manuscriptText.slice(ctxStart, ctxEnd);

    setBusy(true);
    setNotice(null);
    try {
      const res = await fetch('/api/gemini/inline-assist', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          mode,
          selectedText: selected,
          project: draft,
          surroundingContext: surrounding,
        }),
      });
      const data = await res.json();
      if (data.renderedPrompt && navigator.clipboard) {
        await navigator.clipboard.writeText(data.renderedPrompt).catch(() => {});
      }
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'InlineEditorial',
          message: data.message || `Sent ${mode} request to Gemini Partner.`,
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({
        text: data.message || 'Sent highlighted passage to Gemini Partner.',
        isError: !res.ok || data.succeeded === false,
      });
    } catch {
      setNotice({ text: 'Could not reach Gemini Partner for inline suggestion.', isError: true });
    } finally {
      setBusy(false);
    }
  }

  async function handlePasteRewriteIntoSelection() {
    if (manuscriptSelection.end <= manuscriptSelection.start) {
      setNotice({ text: 'Highlight the passage you want to replace first.', isError: true });
      return;
    }
    try {
      const clip = (await navigator.clipboard.readText()).trim();
      if (!clip) {
        setNotice({
          text: 'Clipboard is empty — copy a suggested rewrite from Gemini first.',
          isError: true,
        });
        return;
      }
      const next =
        displayedEditorText.slice(0, manuscriptSelection.start) +
        clip +
        displayedEditorText.slice(manuscriptSelection.end);
      handleEditorTextChange(next);
      setManuscriptSelection({
        start: manuscriptSelection.start,
        end: manuscriptSelection.start + clip.length,
        text: '',
      });
      setNotice({
        text: 'Replaced highlighted passage with clipboard text. Click Save Manuscript (.docx) to keep changes.',
      });
    } catch {
      setNotice({
        text: 'Clipboard read blocked — press Ctrl+V directly inside the editor.',
        isError: true,
      });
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
        setEditorTab('details');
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
      const res = await fetch(`/api/projects/${encodeURIComponent(payload.projectId)}?lockManualEdits=true`, {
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
      await refreshAll();
      const lockedCount = saved.userLockedFields?.length ?? 0;
      setNotice({
        text: `Saved "${saved.metadata.title || 'Untitled'}" locally${lockedCount > 0 ? ` (${lockedCount} manual field${lockedCount === 1 ? '' : 's'} locked against re-scan overwrites)` : ''}.`,
      });
      return saved;
    } catch {
      setNotice({ text: 'Local host unavailable while saving.', isError: true });
      return null;
    } finally {
      setBusy(false);
    }
  }

  async function handleDeleteProject(projectId: string) {
    const title = draft?.projectId === projectId ? (draft.metadata.title || 'this book draft') : 'this book draft';
    if (!window.confirm(`Delete "${title}" from your local bookshelf? (Your original manuscript file on disk will NOT be deleted.)`)) {
      return;
    }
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
          const nextDraft: BookProject = {
            ...draft,
            assets: { ...draft.assets, manuscriptPath: data.path },
          };
          setDraft(nextDraft);
          void checkLocalFile(data.path, setManuscriptInfo);
          // Shift to Local-First Manuscript Scanning immediately on file attach (native .doc/.docx/.rtf/.pdf/etc.)
          void handleLocalScanAutofill(nextDraft, true);
        } else {
          setCoverDims(null);
          setDraft({ ...draft, assets: { ...draft.assets, coverPath: data.path } });
          void checkLocalFile(data.path, setCoverInfo);
        }
      }
    } catch {
      setNotice({ text: 'Desktop file picker requires the Windows app host.', isError: true });
    }
  }

  async function handleInspectKdpDom() {
    setBusy(true);
    setNotice(null);
    try {
      const res = await fetch('/api/kdp/inspect-dom', { method: 'POST' });
      const data = await res.json();
      if (Array.isArray(data.logs)) {
        setLogs(data.logs);
      }
      setNotice({
        text: data.summary || data.error || 'KDP DOM inspection completed.',
        isError: !res.ok || data.succeeded === false,
      });
    } catch {
      setNotice({ text: 'Could not reach local KDP DOM inspector.', isError: true });
    } finally {
      setBusy(false);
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

  async function renderGeminiPrompt(
    promptId: string,
    projectOverride?: BookProject | null,
    excerptOverride?: string
  ) {
    const activeProject = projectOverride ?? draft;
    const activeExcerpt = excerptOverride ?? excerptText;
    setSelectedPromptId(promptId);
    try {
      const res = await fetch('/api/gemini/render-prompt', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          promptId,
          project: activeProject,
          excerpt: activeExcerpt,
        }),
      });
      if (res.ok) {
        const data = await res.json();
        setRenderedPrompt(data.renderedPrompt || '');
      }
    } catch {
      const fallback = catalog.find((c) => c.id === promptId);
      setRenderedPrompt(fallback?.template || '');
    }
  }

  async function handleOpenGeminiPartner() {
    const promptToSend = renderedPrompt.trim();
    if (promptToSend && navigator.clipboard) {
      await navigator.clipboard.writeText(promptToSend).catch(() => {});
    }
    setBusy(true);
    setNotice(null);
    try {
      const res = await fetch('/api/gemini/open-partner', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ prompt: promptToSend }),
      });
      const data = await res.json();
      setLogs((prev) => [
        {
          timestampUtc: new Date().toISOString(),
          stage: 'GeminiPartner',
          message: data.message || 'Launched https://gemini.google.com/',
          isGuardEvent: false,
        },
        ...prev,
      ]);
      setNotice({
        text: data.message || 'Opened Gemini partner at https://gemini.google.com/.',
        isError: !data.succeeded,
      });
    } catch {
      setNotice({
        text: 'Prompt copied to clipboard. Open https://gemini.google.com/ in your browser and paste.',
        isError: true,
      });
    } finally {
      setBusy(false);
    }
  }

  async function handleCopyPrompt() {
    if (!renderedPrompt.trim()) return;
    try {
      await navigator.clipboard.writeText(renderedPrompt);
      setNotice({ text: 'Prompt copied to clipboard — ready to paste into Gemini.' });
    } catch {
      setNotice({
        text: 'Select the prompt text above and press Ctrl+C to copy.',
        isError: true,
      });
    }
  }

  useEffect(() => {
    if (editorTab === 'gemini' && draft && selectedPromptId) {
      void renderGeminiPrompt(selectedPromptId, draft, excerptText);
    }
  }, [editorTab, selectedPromptId]);

  const manuscriptWordCount = useMemo(() => {
    const trimmed = manuscriptText.trim();
    return trimmed ? trimmed.split(/\s+/).length : 0;
  }, [manuscriptText]);

  const filteredBooks = useMemo(() => {
    const q = shelfFilter.trim().toLowerCase();
    if (!q) return projects;
    return projects.filter((p) => (p.metadata.title || '').toLowerCase().includes(q));
  }, [projects, shelfFilter]);

  const filteredCatalog = useMemo(
    () =>
      catalogFilter === 'All'
        ? catalog
        : catalog.filter((item) => item.category === catalogFilter),
    [catalog, catalogFilter]
  );

  const estimatedRoyaltyGbp = useMemo(() => {
    if (!draft) return 0;
    const price = Number(draft.pricing.listPriceGbp) || 0;
    const rate = draft.pricing.royaltyPlan === '70' ? 0.7 : 0.35;
    return Math.max(0, price * rate);
  }, [draft]);

  const authorDisplay = draft
    ? `${draft.metadata.authorFirstName} ${draft.metadata.authorLastName}`.trim() || 'Author not set'
    : '';

  return (
    <div className="studio-root">
      {/* Top Frameless Native Dark Command Ribbon */}
      <header
        className="studio-topbar"
        onMouseDown={(e) => {
          if ((e.target as HTMLElement).closest('button, input, select')) return;
          if (e.button === 0) handleWindowAction('drag');
        }}
        onDoubleClick={(e) => {
          if ((e.target as HTMLElement).closest('button, input, select')) return;
          handleWindowAction('maximize');
        }}
      >
        <div className="topbar-brand">
          <img
            src="/favicon.png"
            alt="DTW Book Publisher emblem"
            width={28}
            height={28}
            style={{ borderRadius: 6 }}
          />
          <div>
            <div className="topbar-title">DTW Book Publisher</div>
            <div className="topbar-sub">Amazon KDP Publishing Studio · Human Authorship First</div>
          </div>
        </div>

        <div className="topbar-right">
          {extStatus.connected ? (
            <span className="pill ok" title={`DTW Browser Bridge v${extStatus.extensionVersion} connected`}>
              CHROME CONNECTED
            </span>
          ) : (
            <button
              type="button"
              className="pill amber"
              style={{ cursor: 'pointer' }}
              title="1-click setup to use your already-logged-in Chrome window"
              onClick={() => void handleConnectChromeHelper()}
            >
              CONNECT MY CHROME
            </button>
          )}
          <button
            type="button"
            className="pill"
            style={{ cursor: 'pointer' }}
            title="Bookshelf on the Go — Export or load books, covers, and settings from a USB drive"
            onClick={() => void handleOpenUsbModal()}
          >
            USB BOOKSHELF
          </button>
          <button
            type="button"
            className={`pill ${updateInfo?.updateAvailable ? 'ok' : ''}`}
            style={{ cursor: 'pointer' }}
            title={
              updateInfo?.updateAvailable
                ? `New version v${updateInfo.latestVersion} available — click to download`
                : `Version ${updateInfo?.currentVersion || '1.2.0'} — click to check for updates`
            }
            onClick={() =>
              updateInfo?.updateAvailable ? setShowUpdateModal(true) : void handleCheckUpdates(true)
            }
          >
            {updateInfo?.updateAvailable ? `UPDATE v${updateInfo.latestVersion}` : 'CHECK UPDATES'}
          </button>
          <span className="pill amber">
            HARD STOP: {guard.safeTerminus.toUpperCase()}
          </span>
          <div className="theme-pills" role="group" aria-label="Studio Theme">
            {(['dark', 'gold', 'copper', 'paper'] as const).map((t) => (
              <button
                key={t}
                type="button"
                className={`theme-pill ${theme === t ? 'active' : ''}`}
                onClick={() => setTheme(t)}
              >
                {t.charAt(0).toUpperCase() + t.slice(1)}
              </button>
            ))}
          </div>
          <div className="win-controls" aria-label="Window Controls">
            <button
              type="button"
              className="win-btn"
              title="Minimize"
              onClick={() => handleWindowAction('minimize')}
            >
              —
            </button>
            <button
              type="button"
              className="win-btn"
              title="Maximize / Restore"
              onClick={() => handleWindowAction('maximize')}
            >
              □
            </button>
            <button
              type="button"
              className="win-btn close"
              title="Close"
              onClick={() => handleWindowAction('close')}
            >
              ×
            </button>
          </div>
        </div>
      </header>

      {/* 3-Pane Sanctum Studio */}
      {showUpdateModal && updateInfo?.updateAvailable && (
        <div
          role="dialog"
          aria-modal="true"
          aria-label="New Version Available"
          style={{
            position: 'fixed',
            inset: 0,
            zIndex: 9999,
            background: 'rgba(0, 0, 0, 0.72)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            padding: 24,
          }}
        >
          <div
            className="editorial-card"
            style={{
              maxWidth: 540,
              width: '100%',
              margin: 0,
              border: '1px solid var(--accent-border)',
              boxShadow: '0 24px 64px rgba(0, 0, 0, 0.7)',
            }}
          >
            <div className="hero-top">
              <div>
                <h2 className="editorial-card-title" style={{ fontSize: 20 }}>
                  A New Version Is Available (v{updateInfo.latestVersion})
                </h2>
                <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                  You are currently running v{updateInfo.currentVersion}. Download the updated installer
                  ({updateInfo.sizeBytes > 0 ? `${(updateInfo.sizeBytes / (1024 * 1024)).toFixed(1)} MB` : 'Windows Installer'})
                  to your Downloads or Desktop folder — nothing launches automatically.
                </p>
              </div>
            </div>

            {updateInfo.releaseNotes && (
              <pre
                style={{
                  marginTop: 14,
                  padding: 12,
                  borderRadius: 8,
                  background: 'var(--bg-input)',
                  border: '1px solid var(--border)',
                  whiteSpace: 'pre-wrap',
                  maxHeight: 160,
                  overflowY: 'auto',
                  fontSize: 13,
                  lineHeight: 1.5,
                  color: 'var(--text-primary)',
                }}
              >
                {updateInfo.releaseNotes}
              </pre>
            )}

            {updateSavedPath && (
              <div className="notice" style={{ marginTop: 12 }}>
                Saved to: <strong>{updateSavedPath}</strong>. Close DTW Book Publisher and double-click
                that file whenever you are ready to install the update.
              </div>
            )}

            <div className="hero-actions" style={{ marginTop: 16, justifyContent: 'flex-end' }}>
              <button
                type="button"
                className="btn-secondary"
                disabled={downloadingUpdate}
                onClick={() => setShowUpdateModal(false)}
              >
                {updateSavedPath ? 'Close' : 'Remind Me Later'}
              </button>
              <button
                type="button"
                className="btn-secondary"
                disabled={downloadingUpdate}
                onClick={() => void handleDownloadUpdate('desktop')}
              >
                {downloadingUpdate ? 'Downloading...' : 'Save to Desktop'}
              </button>
              <button
                type="button"
                className="btn-primary"
                disabled={downloadingUpdate}
                onClick={() => void handleDownloadUpdate('downloads')}
              >
                {downloadingUpdate ? 'Downloading...' : 'Download to Downloads'}
              </button>
            </div>
          </div>
        </div>
      )}

      {showChromeSetupModal && (
        <div
          role="dialog"
          aria-modal="true"
          aria-label="Connect Your Chrome Browser — 1-Time Setup"
          style={{
            position: 'fixed',
            inset: 0,
            zIndex: 9999,
            background: 'rgba(0, 0, 0, 0.76)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            padding: 24,
          }}
        >
          <div
            className="editorial-card"
            style={{
              maxWidth: 620,
              width: '100%',
              margin: 0,
              border: '1px solid var(--accent-border)',
              boxShadow: '0 24px 64px rgba(0, 0, 0, 0.75)',
            }}
          >
            <div className="hero-top">
              <div>
                <h2 className="editorial-card-title" style={{ fontSize: 20 }}>
                  Connect Your Chrome Browser (1-Time 30-Second Setup)
                </h2>
                <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                  This lets DTW Book Publisher work directly inside your already-signed-in Chrome
                  (for Amazon KDP &amp; Gemini) without ever asking for your passwords.
                </p>
              </div>
              <span className={`pill ${extStatus.connected ? 'ok' : 'amber'}`}>
                {extStatus.connected ? '✓ CHROME CONNECTED' : 'WAITING FOR CHROME...'}
              </span>
            </div>

            <div style={{ display: 'flex', flexDirection: 'column', gap: 10, marginTop: 14 }}>
              <div
                style={{
                  padding: '10px 12px',
                  borderRadius: 8,
                  background: 'var(--bg-input)',
                  border: '1px solid var(--border)',
                  display: 'flex',
                  justifyContent: 'space-between',
                  alignItems: 'center',
                  gap: 12,
                }}
              >
                <div>
                  <strong>Step 1:</strong> Open Chrome&apos;s Extensions page (also copies the folder path for you).
                </div>
                <button
                  type="button"
                  className="btn-primary"
                  onClick={() => void handleLaunchChromeExtensionsTab()}
                >
                  Open Chrome Extensions
                </button>
              </div>

              <div
                style={{
                  padding: '10px 12px',
                  borderRadius: 8,
                  background: 'var(--bg-input)',
                  border: '1px solid var(--border)',
                }}
              >
                <strong>Step 2:</strong> In Chrome&apos;s top-right corner, switch{' '}
                <span className="pill accent" style={{ margin: '0 4px' }}>Developer mode ● ON</span>
              </div>

              <div
                style={{
                  padding: '10px 12px',
                  borderRadius: 8,
                  background: 'var(--bg-input)',
                  border: '1px solid var(--border)',
                }}
              >
                <div style={{ marginBottom: 8 }}>
                  <strong>Step 3:</strong> Click <strong>Load unpacked</strong> (top-left in Chrome), press{' '}
                  <strong>Ctrl + V</strong> into the folder bar, and click <strong>Select Folder</strong>:
                </div>
                <div className="file-row">
                  <input
                    readOnly
                    value={extStatus.extensionFolder || 'C:\\Program Files\\DtwBookPublisher\\extension'}
                    onFocus={(e) => e.currentTarget.select()}
                  />
                  <button
                    type="button"
                    className="btn-secondary"
                    onClick={() => void handleCopyExtensionPath()}
                  >
                    Copy Path
                  </button>
                  <button
                    type="button"
                    className="btn-secondary"
                    onClick={() => void handleOpenExtensionFolder()}
                  >
                    Show Folder
                  </button>
                </div>
              </div>

              <div
                style={{
                  padding: '10px 12px',
                  borderRadius: 8,
                  background: 'var(--bg-input)',
                  border: '1px solid var(--border)',
                }}
              >
                <strong>Step 4:</strong> As soon as you select the folder, the badge above will flip
                green to <strong>✓ CHROME CONNECTED</strong> automatically — and stay connected forever!
              </div>
            </div>

            {chromeSetupMsg && (
              <div className="notice" style={{ marginTop: 12 }}>
                {chromeSetupMsg}
              </div>
            )}

            <div className="hero-actions" style={{ marginTop: 16, justifyContent: 'flex-end' }}>
              <button
                type="button"
                className={extStatus.connected ? 'btn-primary' : 'btn-secondary'}
                onClick={() => setShowChromeSetupModal(false)}
              >
                {extStatus.connected ? 'All Done — Back to My Books' : 'Close'}
              </button>
            </div>
          </div>
        </div>
      )}

      {showUsbModal && (
        <div
          role="dialog"
          aria-modal="true"
          aria-label="Bookshelf on the Go — Removable USB Media"
          style={{
            position: 'fixed',
            inset: 0,
            zIndex: 9999,
            background: 'rgba(0, 0, 0, 0.72)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            padding: 24,
          }}
        >
          <div
            className="editorial-card"
            style={{
              maxWidth: 560,
              width: '100%',
              margin: 0,
              border: '1px solid var(--accent-border)',
              boxShadow: '0 24px 64px rgba(0, 0, 0, 0.7)',
            }}
          >
            <div className="hero-top">
              <div>
                <h2 className="editorial-card-title" style={{ fontSize: 20 }}>
                  Bookshelf on the Go (USB Drive)
                </h2>
                <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                  Save copies of all your books, manuscripts, covers, sales history, and studio
                  settings onto your USB drive so you can carry your bookshelf to any computer.
                </p>
              </div>
              <button
                type="button"
                className="btn-secondary"
                disabled={usbBusy}
                onClick={() => void refreshUsbDrives()}
              >
                Refresh USB
              </button>
            </div>

            <div className="grid-form" style={{ marginTop: 14 }}>
              <div className="field full">
                <label htmlFor="usb-drive-select">Detected Removable USB Drive</label>
                {usbDrives.length === 0 ? (
                  <div className="notice">
                    No removable USB drive detected yet. Plug in your personalised USB drive and
                    click <strong>Refresh USB</strong>.
                  </div>
                ) : (
                  <select
                    id="usb-drive-select"
                    value={selectedUsbRoot}
                    onChange={(e) => setSelectedUsbRoot(e.target.value)}
                  >
                    {usbDrives.map((d) => (
                      <option key={d.rootPath} value={d.rootPath}>
                        {d.rootPath} ({d.volumeLabel}) — {(d.freeBytes / (1024 * 1024 * 1024)).toFixed(1)} GB free
                        {d.hasExistingBookshelf ? ` · ${d.existingBookCount} book(s) on USB` : ' · Ready'}
                      </option>
                    ))}
                  </select>
                )}
              </div>

              <div className="field full">
                <label className="checkbox-row">
                  <input
                    type="checkbox"
                    checked={includeUsbInstaller}
                    onChange={(e) => setIncludeUsbInstaller(e.target.checked)}
                  />
                  Also copy DTW Book Publisher installer onto the USB drive (if available on this PC)
                </label>
              </div>
            </div>

            {usbStatusMsg && (
              <div className="notice" style={{ marginTop: 12 }}>
                {usbStatusMsg}
              </div>
            )}

            <div className="hero-actions" style={{ marginTop: 16, justifyContent: 'flex-end' }}>
              <button
                type="button"
                className="btn-secondary"
                disabled={usbBusy}
                onClick={() => setShowUsbModal(false)}
              >
                Close
              </button>
              <button
                type="button"
                className="btn-secondary"
                disabled={usbBusy || !selectedUsbRoot}
                onClick={() => void handleImportFromUsb()}
              >
                {usbBusy ? 'Working...' : 'Load Bookshelf from USB'}
              </button>
              <button
                type="button"
                className="btn-primary"
                disabled={usbBusy || !selectedUsbRoot}
                onClick={() => void handleExportToUsb()}
              >
                {usbBusy ? 'Working...' : 'Export to Removable Media'}
              </button>
            </div>
          </div>
        </div>
      )}

      <div className="studio-body">
        {/* LEFT RAIL — BOOKSHELF */}
        <aside className="pane">
          <div className="pane-header">
            <span className="pane-label">Bookshelf</span>
            <span className="pill accent">{projects.length}</span>
          </div>
          <div className="shelf-controls">
            <input
              type="text"
              className="shelf-filter"
              placeholder="Filter books..."
              value={shelfFilter}
              onChange={(e) => setShelfFilter(e.target.value)}
            />
            <div className="shelf-btn-row">
              <button
                type="button"
                className="btn-primary"
                disabled={busy}
                onClick={() => void handleCreateNew(false)}
              >
                + New Book
              </button>
              <button
                type="button"
                className="btn-secondary"
                disabled={busy}
                onClick={() => void handleCreateNew(true)}
              >
                + Sample
              </button>
            </div>
          </div>
          <div className="pane-scroll">
            {filteredBooks.length === 0 ? (
              <p className="editorial-card-sub" style={{ padding: '6px 4px' }}>
                No local drafts yet. Click <strong>+ New Book</strong> or <strong>+ Sample</strong>{' '}
                above to begin.
              </p>
            ) : (
              filteredBooks.map((book) => (
                <button
                  key={book.projectId}
                  type="button"
                  className={`book-row ${selectedId === book.projectId ? 'active' : ''}`}
                  onClick={() => openProject(book)}
                >
                  <span className="book-row-title">
                    {book.metadata.title || 'Untitled Book Draft'}
                  </span>
                  <span className="book-row-meta">
                    <span>{book.format === 'paperback' ? 'Paperback' : 'Kindle eBook'}</span>
                    <span>£{Number(book.pricing.listPriceGbp || 0).toFixed(2)}</span>
                  </span>
                </button>
              ))
            )}
          </div>
        </aside>

        {/* CENTER WORKSPACE — SANCTUM DESK */}
        <main className="pane">
          {!draft ? (
            <div className="workspace-content">
              <div className="editorial-card">
                <h2 className="editorial-card-title">Welcome to DTW Book Publisher</h2>
                <p className="editorial-card-sub">
                  Select a book from your Bookshelf on the left, or create a new draft to edit your
                  manuscript, collaborate with Gemini for cover art and voice-preserving editorial
                  suggestions, and send your finished book safely to Amazon KDP (always stopping at{' '}
                  <strong>Save as Draft</strong>).
                </p>
                <div className="hero-actions">
                  <button
                    type="button"
                    className="btn-primary"
                    disabled={busy}
                    onClick={() => void handleCreateNew(false)}
                  >
                    + Create New Book
                  </button>
                  <button
                    type="button"
                    className="btn-secondary"
                    disabled={busy}
                    onClick={() => void handleCreateNew(true)}
                  >
                    + Load Sample Book
                  </button>
                </div>
              </div>
            </div>
          ) : (
            <>
              {/* Panoramic Atmospheric Header */}
              <div
                className="sanctum-hero"
                style={{ backgroundImage: 'url(/sanctum-banner.jpg)' }}
              >
                <div className="hero-content">
                  <h1 className="hero-title">{draft.metadata.title || 'Untitled Book Draft'}</h1>
                  <div className="pill-row">
                    <span className="pill accent">
                      {draft.format === 'paperback' ? 'Paperback' : 'Kindle eBook'}
                    </span>
                    <span className="pill">{authorDisplay}</span>
                    <span className="pill ok">
                      £{Number(draft.pricing.listPriceGbp || 0).toFixed(2)} · £
                      {estimatedRoyaltyGbp.toFixed(2)} royalty
                    </span>
                    <span className="pill violet">
                      AI Text: {draft.metadata.aiDisclosure?.text || 'None'}
                    </span>
                    {manuscriptWordCount > 0 && (
                      <span className="pill">{manuscriptWordCount.toLocaleString()} words</span>
                    )}
                  </div>
                </div>
                <div className="hero-actions">
                  <button
                    type="button"
                    className="btn-secondary"
                    disabled={busy}
                    title="Reads your attached .doc / .docx / .rtf / .pdf locally offline and fills chapters & metadata"
                    onClick={() => void handleLocalScanAutofill()}
                  >
                    Scan Manuscript Locally
                  </button>
                  <button
                    type="button"
                    className="btn-secondary"
                    disabled={busy}
                    onClick={() => void handleSaveDraft()}
                  >
                    Save Draft
                  </button>
                  <button
                    type="button"
                    className="btn-primary"
                    disabled={busy}
                    onClick={() => void handleRunPipeline('live')}
                  >
                    Send to Amazon KDP (Safe Draft)
                  </button>
                </div>
              </div>

              {/* Sanctum Tab Bar */}
              <nav className="sanctum-tabs" role="tablist">
                <button
                  type="button"
                  role="tab"
                  aria-selected={editorTab === 'details'}
                  className={`sanctum-tab ${editorTab === 'details' ? 'active' : ''}`}
                  onClick={() => setEditorTab('details')}
                >
                  1. Details &amp; AI
                </button>
                <button
                  type="button"
                  role="tab"
                  aria-selected={editorTab === 'assets'}
                  className={`sanctum-tab ${editorTab === 'assets' ? 'active' : ''}`}
                  onClick={() => setEditorTab('assets')}
                >
                  2. Manuscript &amp; Cover
                </button>
                <button
                  type="button"
                  role="tab"
                  aria-selected={editorTab === 'pricing'}
                  className={`sanctum-tab ${editorTab === 'pricing' ? 'active' : ''}`}
                  onClick={() => setEditorTab('pricing')}
                >
                  3. Pricing &amp; KDP
                </button>
                <button
                  type="button"
                  role="tab"
                  aria-selected={editorTab === 'gemini'}
                  className={`sanctum-tab ${editorTab === 'gemini' ? 'active' : ''}`}
                  onClick={() => setEditorTab('gemini')}
                >
                  4. Gemini Partner
                </button>
                <button
                  type="button"
                  role="tab"
                  aria-selected={editorTab === 'bible'}
                  className={`sanctum-tab ${editorTab === 'bible' ? 'active' : ''}`}
                  onClick={() => setEditorTab('bible')}
                >
                  5. Cast &amp; Continuity ({draft.storyBible?.length ?? 0})
                </button>
              </nav>

              {/* Tab Content */}
              <div className="workspace-content">
                {notice && (
                  <div className={`notice-bar ${notice.isError ? 'error' : ''}`} role="status">
                    {notice.text}
                  </div>
                )}

                {autofillProposal && (
                  <div
                    ref={proposalCardRef}
                    className="editorial-card"
                    style={{ borderLeftColor: 'var(--sem-violet)' }}
                  >
                    <div
                      style={{
                        display: 'flex',
                        justifyContent: 'space-between',
                        alignItems: 'center',
                        gap: 10,
                        marginBottom: 10,
                      }}
                    >
                      <div>
                        <h2 className="editorial-card-title">
                          {autofillProposal.capturedFromGemini
                            ? 'AI Partner Suggestions — Already Applied to Empty Fields (Pick Blurb Style or Refine)'
                            : 'Local Scan Suggestions — Pick Blurb Style or Refine'}
                        </h2>
                        <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                          Blank fields below were updated automatically. Choose an alternative blurb style or tweak any box and click <strong>Overwrite &amp; Save All</strong>.
                        </p>
                      </div>
                      <button
                        type="button"
                        className="btn-secondary"
                        onClick={() => setAutofillProposal(null)}
                      >
                        Done / Hide Panel
                      </button>
                    </div>

                    <div className="catalog-grid">
                      {autofillProposal.blurbOptions.map((opt) => (
                        <button
                          key={opt.style}
                          type="button"
                          className={`catalog-card ${editedProposalBlurb === opt.blurbHtml ? 'selected' : ''}`}
                          onClick={() => setEditedProposalBlurb(opt.blurbHtml)}
                        >
                          <span className="pill violet" style={{ alignSelf: 'flex-start' }}>
                            {opt.label}
                          </span>
                          <span className="catalog-card-summary">
                            {opt.blurbHtml.replace(/<[^>]+>/g, ' ').trim()}
                          </span>
                        </button>
                      ))}
                    </div>

                    <div className="grid-form">
                      <div className="field">
                        <label htmlFor="prop-title">Suggested Title (Editable)</label>
                        <input
                          id="prop-title"
                          value={editedProposalTitle}
                          onChange={(e) => setEditedProposalTitle(e.target.value)}
                        />
                      </div>
                      <div className="field">
                        <label htmlFor="prop-sub">Suggested Subtitle (Editable)</label>
                        <input
                          id="prop-sub"
                          value={editedProposalSubtitle}
                          onChange={(e) => setEditedProposalSubtitle(e.target.value)}
                        />
                      </div>
                      <div className="field">
                        <label htmlFor="prop-af">Author First Name</label>
                        <input
                          id="prop-af"
                          value={editedProposalAuthorFirst}
                          onChange={(e) => setEditedProposalAuthorFirst(e.target.value)}
                        />
                      </div>
                      <div className="field">
                        <label htmlFor="prop-al">Author Last Name</label>
                        <input
                          id="prop-al"
                          value={editedProposalAuthorLast}
                          onChange={(e) => setEditedProposalAuthorLast(e.target.value)}
                        />
                      </div>
                      <div className="field full">
                        <label htmlFor="prop-blurb">Selected Blurb (Editable)</label>
                        <textarea
                          id="prop-blurb"
                          value={editedProposalBlurb}
                          onChange={(e) => setEditedProposalBlurb(e.target.value)}
                        />
                      </div>
                      <div className="field full">
                        <label htmlFor="prop-kw">Suggested 7 Keywords (Editable)</label>
                        <input
                          id="prop-kw"
                          value={editedProposalKeywords}
                          onChange={(e) => setEditedProposalKeywords(e.target.value)}
                        />
                      </div>
                      <div className="field full">
                        <label htmlFor="prop-cat">Suggested Categories (Editable, one per line)</label>
                        <textarea
                          id="prop-cat"
                          style={{ minHeight: 70 }}
                          value={editedProposalCategories}
                          onChange={(e) => setEditedProposalCategories(e.target.value)}
                        />
                      </div>
                    </div>

                    {autofillProposal.storyBibleEntries.length > 0 && (
                      <div style={{ marginTop: 10 }}>
                        <div className="pane-label" style={{ marginBottom: 6 }}>
                          Cast &amp; Continuity Entries to Import
                        </div>
                        <div className="pill-row">
                          {autofillProposal.storyBibleEntries.map((entry) => (
                            <label
                              key={entry.id}
                              className="pill"
                              style={{ cursor: 'pointer', userSelect: 'none' }}
                            >
                              <input
                                type="checkbox"
                                checked={selectedBibleIds[entry.id] !== false}
                                onChange={(e) =>
                                  setSelectedBibleIds({
                                    ...selectedBibleIds,
                                    [entry.id]: e.target.checked,
                                  })
                                }
                              />
                              <span>
                                [{entry.kind}] {entry.name}
                              </span>
                            </label>
                          ))}
                        </div>
                      </div>
                    )}

                    <div className="hero-actions" style={{ marginTop: 14 }}>
                      <button
                        type="button"
                        className="btn-primary"
                        onClick={() => void handleApplyAutofillProposal()}
                      >
                        Overwrite &amp; Save All Above Into Book Details
                      </button>
                    </div>
                  </div>
                )}

                {editorTab === 'details' && (
                  <>
                    <div className="editorial-card">
                      <div className="hero-top">
                        <div>
                          <h2 className="editorial-card-title">
                            {draft.assets.manuscriptPath
                              ? 'Local-First Manuscript Scan & Book Readiness'
                              : 'Step 1: Attach Your Book Manuscript (.doc, .docx, .rtf, .pdf, .txt)'}
                          </h2>
                          <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                            {draft.assets.manuscriptPath
                              ? 'Basic chapters, title, author, blurb, keywords, categories, and Cast & Continuity are extracted locally right on your PC — no browser needed. Only escalate to your AI browser partner if you want extra polish.'
                              : 'Attach your Word (.doc or .docx), RTF, PDF, EPUB, or text manuscript and DTW will scan it locally offline to fill in your chapters and book boxes automatically.'}
                          </p>
                        </div>
                        {!draft.assets.manuscriptPath && (
                          <div className="hero-actions">
                            <button
                              type="button"
                              className="btn-primary"
                              disabled={busy}
                              onClick={() => void handleBrowseFile('manuscript')}
                            >
                              Attach Manuscript...
                            </button>
                          </div>
                        )}
                      </div>

                      {draft.assets.manuscriptPath && (
                        <>
                          <div className="pill-row" style={{ marginTop: 12 }}>
                            <span className="pill ok">
                              Manuscript: {manuscriptWordCount.toLocaleString()} words · {analysis?.sections?.length ?? 0} chapter(s)
                            </span>
                            <span className={`pill ${!isPlaceholderBookTitle(draft.metadata.title) ? 'ok' : 'amber'}`}>
                              {!isPlaceholderBookTitle(draft.metadata.title) ? 'Title: Ready' : 'Needs: Title'}
                            </span>
                            <span className={`pill ${draft.metadata.authorFirstName || draft.metadata.authorLastName ? 'ok' : 'amber'}`}>
                              {draft.metadata.authorFirstName || draft.metadata.authorLastName
                                ? `Author: ${`${draft.metadata.authorFirstName} ${draft.metadata.authorLastName}`.trim()}`
                                : 'Needs: Author Name'}
                            </span>
                            <span className={`pill ${draft.assets.coverPath ? 'ok' : 'amber'}`}>
                              {draft.assets.coverPath ? 'Cover: Attached' : 'Needs: Cover Image'}
                            </span>
                            <span className="pill accent">
                              Price: £{Number(draft.pricing.listPriceGbp || 0).toFixed(2)} ({draft.format === 'paperback' ? 'Paperback' : 'Kindle eBook'})
                            </span>
                          </div>

                          {lastScanSummary && (
                            <div className="notice" style={{ marginTop: 10, fontSize: 13 }}>
                              {lastScanSummary}
                            </div>
                          )}

                          <div className="autofill-action-strip">
                            <div className="autofill-action-group">
                              <button
                                type="button"
                                className="btn-primary"
                                disabled={busy}
                                title="Runs 100% offline in C# — reads .doc / .docx / .rtf / .pdf and populates blank fields + chapters instantly"
                                onClick={() => void handleLocalScanAutofill()}
                              >
                                Local Scan: Extract Chapters &amp; Fill Fields (Offline)
                              </button>
                              <button
                                type="button"
                                className="btn-secondary"
                                disabled={busy}
                                title="Optional: sends manuscript excerpts to your logged-in Gemini / ChatGPT / Claude Chrome tab for richer blurb & category suggestions"
                                onClick={() => void handleAutoFillWithGemini()}
                              >
                                Optional: Enhance with AI Partner (Chrome Browser)
                              </button>
                              <button
                                type="button"
                                className="btn-secondary"
                                disabled={busy}
                                onClick={() => setEditorTab('assets')}
                              >
                                View Chapters &amp; Writing Desk ({analysis?.sections?.length ?? 0}) →
                              </button>
                            </div>
                          </div>
                        </>
                      )}
                    </div>

                    <div className="editorial-card">
                      <h2 className="editorial-card-title">Book Metadata &amp; KDP AI Disclosure</h2>
                      <p className="editorial-card-sub">
                        Core title, author, listing blurb, keywords, and Amazon KDP&apos;s mandatory
                        AI-generated content declaration. Fields populated automatically show a badge below.
                      </p>
                      <div className="grid-form">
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
                      <div className={`field full ${isPresetPlaceholder(draft.metadata.title) ? 'field-preset' : updatedFieldBadges.title === 'ai' ? 'field-updated-ai' : updatedFieldBadges.title === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="title">Book Title</label>
                          {isPresetPlaceholder(draft.metadata.title) ? (
                            <span className="field-updated-badge preset">Edit Preset</span>
                          ) : isFieldUserLocked(draft, 'title') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.title && updatedFieldBadges.title !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.title === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.title === 'ai' ? 'Filled by AI Partner' : 'Filled Locally'}
                            </span>
                          ) : null}
                        </div>
                        <input
                          id="title"
                          value={draft.metadata.title}
                          onFocus={(e) => {
                            if (isPresetPlaceholder(e.currentTarget.value)) e.currentTarget.select();
                          }}
                          onChange={(e) => {
                            const val = e.target.value;
                            setDraft({
                              ...draft,
                              metadata: { ...draft.metadata, title: val },
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'title', val),
                            });
                          }}
                        />
                      </div>
                      <div className={`field full ${isPresetPlaceholder(draft.metadata.subtitle) ? 'field-preset' : updatedFieldBadges.subtitle === 'ai' ? 'field-updated-ai' : updatedFieldBadges.subtitle === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="subtitle">Subtitle (Optional)</label>
                          {isFieldUserLocked(draft, 'subtitle') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.subtitle && updatedFieldBadges.subtitle !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.subtitle === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.subtitle === 'ai' ? 'Filled by AI Partner' : 'Filled Locally'}
                            </span>
                          ) : null}
                        </div>
                        <input
                          id="subtitle"
                          value={draft.metadata.subtitle}
                          onChange={(e) => {
                            const val = e.target.value;
                            setDraft({
                              ...draft,
                              metadata: { ...draft.metadata, subtitle: val },
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'subtitle', val),
                            });
                          }}
                        />
                      </div>
                      <div className={`field ${isPresetPlaceholder(draft.metadata.authorFirstName) ? 'field-preset' : updatedFieldBadges.authorFirst === 'ai' ? 'field-updated-ai' : updatedFieldBadges.authorFirst === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="author-first">Author First Name</label>
                          {isPresetPlaceholder(draft.metadata.authorFirstName) ? (
                            <span className="field-updated-badge preset">Edit Preset</span>
                          ) : isFieldUserLocked(draft, 'authorFirstName') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.authorFirst && updatedFieldBadges.authorFirst !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.authorFirst === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.authorFirst === 'ai' ? 'AI Partner' : 'Local Scan'}
                            </span>
                          ) : null}
                        </div>
                        <input
                          id="author-first"
                          placeholder="First name"
                          value={draft.metadata.authorFirstName}
                          onFocus={(e) => {
                            if (isPresetPlaceholder(e.currentTarget.value)) e.currentTarget.select();
                          }}
                          onChange={(e) => {
                            const val = e.target.value;
                            setDraft({
                              ...draft,
                              metadata: { ...draft.metadata, authorFirstName: val },
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'authorFirstName', val),
                            });
                          }}
                        />
                      </div>
                      <div className={`field ${isPresetPlaceholder(draft.metadata.authorLastName) ? 'field-preset' : updatedFieldBadges.authorLast === 'ai' ? 'field-updated-ai' : updatedFieldBadges.authorLast === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="author-last">Author Last Name</label>
                          {isPresetPlaceholder(draft.metadata.authorLastName) ? (
                            <span className="field-updated-badge preset">Edit Preset</span>
                          ) : isFieldUserLocked(draft, 'authorLastName') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.authorLast && updatedFieldBadges.authorLast !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.authorLast === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.authorLast === 'ai' ? 'AI Partner' : 'Local Scan'}
                            </span>
                          ) : null}
                        </div>
                        <input
                          id="author-last"
                          placeholder="Last name"
                          value={draft.metadata.authorLastName}
                          onFocus={(e) => {
                            if (isPresetPlaceholder(e.currentTarget.value)) e.currentTarget.select();
                          }}
                          onChange={(e) => {
                            const val = e.target.value;
                            setDraft({
                              ...draft,
                              metadata: { ...draft.metadata, authorLastName: val },
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'authorLastName', val),
                            });
                          }}
                        />
                      </div>
                      <div className={`field full ${updatedFieldBadges.blurb === 'ai' ? 'field-updated-ai' : updatedFieldBadges.blurb === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="blurb">Book Description / Blurb</label>
                          {isFieldUserLocked(draft, 'descriptionHtml') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.blurb && updatedFieldBadges.blurb !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.blurb === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.blurb === 'ai' ? 'Filled by AI Partner' : 'Filled Locally'}
                            </span>
                          ) : null}
                        </div>
                        <textarea
                          id="blurb"
                          value={draft.metadata.descriptionHtml}
                          onChange={(e) => {
                            const val = e.target.value;
                            setDraft({
                              ...draft,
                              metadata: { ...draft.metadata, descriptionHtml: val },
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'descriptionHtml', val),
                            });
                          }}
                        />
                      </div>
                      <div className={`field full ${updatedFieldBadges.keywords === 'ai' ? 'field-updated-ai' : updatedFieldBadges.keywords === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="keywords">Keywords (up to 7, comma-separated)</label>
                          {isFieldUserLocked(draft, 'keywords') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.keywords && updatedFieldBadges.keywords !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.keywords === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.keywords === 'ai' ? 'Filled by AI Partner' : 'Filled Locally'}
                            </span>
                          ) : null}
                        </div>
                        <input
                          id="keywords"
                          value={keywordsText}
                          onChange={(e) => {
                            const val = e.target.value;
                            setKeywordsText(val);
                            setDraft({
                              ...draft,
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'keywords', val),
                            });
                          }}
                          placeholder="cozy mystery, british coast, village detective"
                        />
                      </div>
                      <div className={`field full ${updatedFieldBadges.categories === 'ai' ? 'field-updated-ai' : updatedFieldBadges.categories === 'local' ? 'field-updated' : ''}`}>
                        <div className="field-label-row">
                          <label htmlFor="categories">Categories (up to 3, one per line)</label>
                          {isFieldUserLocked(draft, 'categories') ? (
                            <span className="field-updated-badge locked">Locked By You</span>
                          ) : updatedFieldBadges.categories && updatedFieldBadges.categories !== 'preset' ? (
                            <span className={`field-updated-badge ${updatedFieldBadges.categories === 'ai' ? 'ai' : ''}`}>
                              {updatedFieldBadges.categories === 'ai' ? 'Filled by AI Partner' : 'Filled Locally'}
                            </span>
                          ) : null}
                        </div>
                        <textarea
                          id="categories"
                          value={categoriesText}
                          onChange={(e) => {
                            const val = e.target.value;
                            setCategoriesText(val);
                            setDraft({
                              ...draft,
                              userLockedFields: withUserFieldLock(draft.userLockedFields, 'categories', val),
                            });
                          }}
                          placeholder="Fiction > Mystery & Detective > Cozy"
                        />
                      </div>
                      <div className="field">
                        <label htmlFor="ai-text">AI Disclosure — Text</label>
                        <select
                          id="ai-text"
                          value={draft.metadata.aiDisclosure.text}
                          onChange={(e) =>
                            setDraft({
                              ...draft,
                              metadata: {
                                ...draft.metadata,
                                aiDisclosure: {
                                  ...draft.metadata.aiDisclosure,
                                  text: e.target.value,
                                },
                              },
                            })
                          }
                        >
                          <option value="None">None (100% Human Written)</option>
                          <option value="AI-Assisted">AI-Assisted (Editorial suggestions)</option>
                          <option value="AI-Generated">AI-Generated</option>
                        </select>
                      </div>
                      <div className="field">
                        <label htmlFor="ai-images">AI Disclosure — Cover / Images</label>
                        <select
                          id="ai-images"
                          value={draft.metadata.aiDisclosure.images}
                          onChange={(e) =>
                            setDraft({
                              ...draft,
                              metadata: {
                                ...draft.metadata,
                                aiDisclosure: {
                                  ...draft.metadata.aiDisclosure,
                                  images: e.target.value,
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
                      <div className="field">
                        <label htmlFor="ai-trans">AI Disclosure — Translations</label>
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
                  </div>
                  </>
                )}

                {editorTab === 'assets' && (
                  <>
                    <div className="editorial-card">
                      <h2 className="editorial-card-title">Attached Files (Manuscript &amp; Cover)</h2>
                      <p className="editorial-card-sub">
                        Attach local files from disk — cover thumbnails render immediately in the
                        right-hand Cover Inspector.
                      </p>
                      <div className="grid-form">
                        <div className="field full">
                          <label htmlFor="manuscript-path">
                            Manuscript File (.doc, .docx, .pdf, .epub, .odt, .rtf, .txt, .md, .html)
                          </label>
                          <div className="file-row">
                            <input
                              id="manuscript-path"
                              value={draft.assets.manuscriptPath}
                              onChange={(e) => {
                                const val = e.target.value;
                                setDraft({
                                  ...draft,
                                  assets: { ...draft.assets, manuscriptPath: val },
                                });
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
                            <span className="editorial-card-sub" style={{ margin: '4px 0 0' }}>
                              {manuscriptInfo.exists
                                ? `Verified on disk: ${manuscriptInfo.fileName} (${Math.max(1, Math.round(manuscriptInfo.sizeBytes / 1024))} KB)`
                                : 'File not found at that path yet.'}
                            </span>
                          )}
                        </div>

                        <div className="field full">
                          <label htmlFor="cover-path">
                            {draft.format === 'paperback'
                              ? 'Cover File (.pdf wrap-around for direct KDP print upload, or .jpg/.png front cover for KDP Cover Creator)'
                              : 'Cover Image (.jpg, .png, .webp — auto-converted to JPG for KDP)'}
                          </label>
                          <div className="file-row">
                            <input
                              id="cover-path"
                              value={draft.assets.coverPath}
                              onChange={(e) => {
                                const val = e.target.value;
                                setCoverDims(null);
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
                            <button
                              type="button"
                              className="btn-primary"
                              disabled={busy}
                              onClick={() => void handleCaptureCoverFromGemini(false)}
                            >
                              Generate &amp; Capture Cover (Gemini)
                            </button>
                            <button
                              type="button"
                              className="btn-secondary"
                              disabled={busy}
                              onClick={() => void handleCaptureCoverFromGemini(true)}
                            >
                              Capture Latest Image
                            </button>
                          </div>
                          {coverInfo && (
                            <span className="editorial-card-sub" style={{ margin: '4px 0 0' }}>
                              {coverInfo.exists
                                ? `Verified on disk: ${coverInfo.fileName} (${Math.max(1, Math.round(coverInfo.sizeBytes / 1024))} KB${coverDims ? ` · ${coverDims.w}×${coverDims.h}px` : ''})`
                                : 'Cover image not found at that path yet.'}
                            </span>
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

                        {draft.format === 'paperback' && (
                          <div className="field full" style={{ marginTop: 8, paddingTop: 12, borderTop: '1px solid var(--border)' }}>
                            <div className="pane-label" style={{ marginBottom: 8 }}>
                              Paperback Print Options (Auto-Filled on KDP Print Content Tab)
                            </div>
                            <div className="grid-form">
                              <div className="field full">
                                <label className="checkbox-row">
                                  <input
                                    type="checkbox"
                                    checked={draft.paperback?.useFreeKdpIsbn ?? true}
                                    onChange={(e) =>
                                      setDraft({
                                        ...draft,
                                        paperback: {
                                          useFreeKdpIsbn: e.target.checked,
                                          inkAndPaperType: draft.paperback?.inkAndPaperType ?? 'Black & white interior with cream paper',
                                          trimSize: draft.paperback?.trimSize ?? '6 x 9 in',
                                          bleed: draft.paperback?.bleed ?? 'No Bleed',
                                          coverFinish: draft.paperback?.coverFinish ?? 'Matte',
                                        },
                                      })
                                    }
                                  />
                                  Assign a Free KDP ISBN automatically (recommended)
                                </label>
                              </div>
                              <div className="field">
                                <label htmlFor="pb-ink">Ink &amp; Paper Type</label>
                                <select
                                  id="pb-ink"
                                  value={draft.paperback?.inkAndPaperType ?? 'Black & white interior with cream paper'}
                                  onChange={(e) =>
                                    setDraft({
                                      ...draft,
                                      paperback: {
                                        useFreeKdpIsbn: draft.paperback?.useFreeKdpIsbn ?? true,
                                        inkAndPaperType: e.target.value,
                                        trimSize: draft.paperback?.trimSize ?? '6 x 9 in',
                                        bleed: draft.paperback?.bleed ?? 'No Bleed',
                                        coverFinish: draft.paperback?.coverFinish ?? 'Matte',
                                      },
                                    })
                                  }
                                >
                                  <option value="Black & white interior with cream paper">Black &amp; white interior with cream paper (Standard Novel)</option>
                                  <option value="Black & white interior with white paper">Black &amp; white interior with white paper</option>
                                  <option value="Standard color interior with white paper">Standard color interior with white paper</option>
                                  <option value="Premium color interior with white paper">Premium color interior with white paper</option>
                                </select>
                              </div>
                              <div className="field">
                                <label htmlFor="pb-trim">Trim Size</label>
                                <select
                                  id="pb-trim"
                                  value={draft.paperback?.trimSize ?? '6 x 9 in'}
                                  onChange={(e) =>
                                    setDraft({
                                      ...draft,
                                      paperback: {
                                        useFreeKdpIsbn: draft.paperback?.useFreeKdpIsbn ?? true,
                                        inkAndPaperType: draft.paperback?.inkAndPaperType ?? 'Black & white interior with cream paper',
                                        trimSize: e.target.value,
                                        bleed: draft.paperback?.bleed ?? 'No Bleed',
                                        coverFinish: draft.paperback?.coverFinish ?? 'Matte',
                                      },
                                    })
                                  }
                                >
                                  <option value="6 x 9 in">6 x 9 in (Standard Paperback)</option>
                                  <option value="5.5 x 8.5 in">5.5 x 8.5 in (Digest Novel)</option>
                                  <option value="5 x 8 in">5 x 8 in (Compact Novel)</option>
                                </select>
                              </div>
                              <div className="field">
                                <label htmlFor="pb-bleed">Bleed Settings</label>
                                <select
                                  id="pb-bleed"
                                  value={draft.paperback?.bleed ?? 'No Bleed'}
                                  onChange={(e) =>
                                    setDraft({
                                      ...draft,
                                      paperback: {
                                        useFreeKdpIsbn: draft.paperback?.useFreeKdpIsbn ?? true,
                                        inkAndPaperType: draft.paperback?.inkAndPaperType ?? 'Black & white interior with cream paper',
                                        trimSize: draft.paperback?.trimSize ?? '6 x 9 in',
                                        bleed: e.target.value,
                                        coverFinish: draft.paperback?.coverFinish ?? 'Matte',
                                      },
                                    })
                                  }
                                >
                                  <option value="No Bleed">No Bleed (Standard Text)</option>
                                  <option value="Bleed (PDF only)">Bleed (Full-Page Art / PDF Only)</option>
                                </select>
                              </div>
                              <div className="field">
                                <label htmlFor="pb-finish">Paperback Cover Finish</label>
                                <select
                                  id="pb-finish"
                                  value={draft.paperback?.coverFinish ?? 'Matte'}
                                  onChange={(e) =>
                                    setDraft({
                                      ...draft,
                                      paperback: {
                                        useFreeKdpIsbn: draft.paperback?.useFreeKdpIsbn ?? true,
                                        inkAndPaperType: draft.paperback?.inkAndPaperType ?? 'Black & white interior with cream paper',
                                        trimSize: draft.paperback?.trimSize ?? '6 x 9 in',
                                        bleed: draft.paperback?.bleed ?? 'No Bleed',
                                        coverFinish: e.target.value,
                                      },
                                    })
                                  }
                                >
                                  <option value="Matte">Matte (Soft Classic Finish)</option>
                                  <option value="Glossy">Glossy (Bright Sheen)</option>
                                </select>
                              </div>
                            </div>
                          </div>
                        )}
                      </div>
                    </div>

                    {/* Distraction-Free Author's Writing Desk (Simple UI, Smart UX) */}
                    <div className="editorial-card">
                      <div
                        style={{
                          display: 'flex',
                          flexWrap: 'wrap',
                          justifyContent: 'space-between',
                          alignItems: 'center',
                          gap: 10,
                          marginBottom: 8,
                        }}
                      >
                        <div>
                          <h2 className="editorial-card-title">
                            Author&apos;s Writing Desk (.doc / .docx / .rtf / .pdf / .epub / .odt / .html / .md / .txt)
                          </h2>
                          <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                            Distraction-free writing canvas with floating selection formatting,{' '}
                            <code>/</code> block commands, Smart Paste, Focus Mode, and automatic local snapshots.
                          </p>
                        </div>
                        <div className="hero-actions">
                          <button
                            type="button"
                            className="btn-primary"
                            disabled={busy || (!manuscriptText.trim() && !draft.assets.manuscriptPath.trim())}
                            onClick={() => void handleLocalScanAutofill()}
                          >
                            Scan Chapters &amp; Fill Details (Local)
                          </button>
                          <button
                            type="button"
                            className="btn-secondary"
                            disabled={busy || !draft.assets.manuscriptPath.trim()}
                            onClick={() => void loadManuscriptContent(draft.assets.manuscriptPath)}
                          >
                            Reload Attached File
                          </button>
                          <button
                            type="button"
                            className="btn-secondary"
                            disabled={busy}
                            onClick={() => void handleFinalEditorialPass()}
                          >
                            Final Editorial Pass (AI)
                          </button>
                        </div>
                      </div>

                      {/* Quick Book Front/Back Matter Templates */}
                      <div className="inline-assist-bar" style={{ marginTop: 4, padding: '6px 10px' }}>
                        <span style={{ fontSize: 12, fontWeight: 700, letterSpacing: '0.05em', textTransform: 'uppercase', color: 'var(--text-secondary)' }}>
                          Book Templates:
                        </span>
                        <div className="hero-actions">
                          <button type="button" className="rich-tb-btn" onClick={() => insertSectionIntoManuscript('titlepage')}>
                            + Title Page
                          </button>
                          <button type="button" className="rich-tb-btn" onClick={() => insertSectionIntoManuscript('copyright')}>
                            + Copyright
                          </button>
                          <button type="button" className="rich-tb-btn" onClick={() => insertSectionIntoManuscript('dedication')}>
                            + Dedication
                          </button>
                          <button type="button" className="rich-tb-btn" onClick={() => insertSectionIntoManuscript('chapter')}>
                            + Chapter
                          </button>
                          <button type="button" className="rich-tb-btn" onClick={() => insertSectionIntoManuscript('about')}>
                            + About Author
                          </button>
                        </div>
                      </div>

                      {analysis && analysis.sections.length > 0 && (
                        <div style={{ margin: '10px 0 12px' }}>
                          <div className="chapter-active-banner" role="status">
                            <div>
                              <div className="chapter-active-title">
                                {activeSection && activeSectionIdx !== null
                                  ? `Editing Section ${activeSectionIdx + 1} of ${analysis.sections.length}: ${activeSection.heading}`
                                  : `Editing Full Manuscript (${analysis.sections.length} Section${analysis.sections.length === 1 ? '' : 's'})`}
                              </div>
                              <div className="chapter-active-sub">
                                {activeSection
                                  ? `${activeSection.wordCount.toLocaleString()} words in this section · Click any card below to switch`
                                  : `${manuscriptWordCount.toLocaleString()} total words · ~${analysis.estimatedReadingMinutes} min read${analysis.heuristicScan?.usedUnstructuredFallback ? ` · ${analysis.heuristicScan.fallbackReason}` : ''}`}
                              </div>
                              {analysis.heuristicScan && (
                                <div className="pill-row" style={{ marginTop: 4 }}>
                                  {analysis.heuristicScan.usedUnstructuredFallback && (
                                    <span className="pill amber">Unstructured Draft Fallback</span>
                                  )}
                                  <span className="pill">Prose: {analysis.heuristicScan.proseBlockCount}</span>
                                  <span className="pill">Dialogue: {analysis.heuristicScan.dialogueBlockCount}</span>
                                  {analysis.heuristicScan.sceneShiftCount > 0 && (
                                    <span className="pill">Scene Shifts: {analysis.heuristicScan.sceneShiftCount}</span>
                                  )}
                                  {(analysis.heuristicScan.backstoryCues?.length ?? 0) > 0 && (
                                    <span className="pill violet">
                                      Backstory Cues: {analysis.heuristicScan.backstoryCues?.length}
                                    </span>
                                  )}
                                </div>
                              )}
                              {activeSection && activeSectionIdx !== null && isPresetPlaceholder(activeSection.heading) && (
                                <div className="chapter-rename-row">
                                  <input
                                    type="text"
                                    placeholder="Rename preset heading (e.g. Chapter 1: Arrival)"
                                    value={chapterRenameInput}
                                    onChange={(e) => setChapterRenameInput(e.target.value)}
                                    onKeyDown={(e) => {
                                      if (e.key === 'Enter' && chapterRenameInput.trim()) {
                                        void handleSaveCustomChapterHeading(activeSectionIdx, chapterRenameInput);
                                      }
                                    }}
                                  />
                                  <button
                                    type="button"
                                    className="btn-primary"
                                    style={{ padding: '4px 9px', fontSize: 12 }}
                                    disabled={!chapterRenameInput.trim()}
                                    onClick={() => void handleSaveCustomChapterHeading(activeSectionIdx, chapterRenameInput)}
                                  >
                                    Lock Heading
                                  </button>
                                </div>
                              )}
                            </div>
                            <div className="hero-actions">
                              {activeSectionIdx !== null && (
                                <>
                                  <button
                                    type="button"
                                    className="btn-secondary"
                                    style={{ padding: '5px 10px', fontSize: 12 }}
                                    disabled={activeSectionIdx <= 0}
                                    onClick={() => {
                                      setActiveSectionIdx((i) => (i !== null && i > 0 ? i - 1 : 0));
                                      setChapterReview(null);
                                      setManuscriptSelection({ start: 0, end: 0, text: '' });
                                    }}
                                  >
                                    ← Prev
                                  </button>
                                  <button
                                    type="button"
                                    className="btn-secondary"
                                    style={{ padding: '5px 10px', fontSize: 12 }}
                                    disabled={activeSectionIdx >= analysis.sections.length - 1}
                                    onClick={() => {
                                      setActiveSectionIdx((i) =>
                                        i !== null && i < analysis.sections.length - 1 ? i + 1 : i
                                      );
                                      setChapterReview(null);
                                      setManuscriptSelection({ start: 0, end: 0, text: '' });
                                    }}
                                  >
                                    Next →
                                  </button>
                                  <button
                                    type="button"
                                    className="btn-secondary"
                                    style={{ padding: '5px 10px', fontSize: 12 }}
                                    onClick={() => {
                                      setActiveSectionIdx(null);
                                      setChapterReview(null);
                                      setManuscriptSelection({ start: 0, end: 0, text: '' });
                                    }}
                                  >
                                    Show Full Book
                                  </button>
                                </>
                              )}
                              {activeSection && (
                                <button
                                  type="button"
                                  className="btn-secondary"
                                  style={{ padding: '5px 10px', fontSize: 12 }}
                                  disabled={busy}
                                  onClick={() => void handleSendActiveChapterToGemini()}
                                >
                                  Ask AI Partner About This Chapter
                                </button>
                              )}
                            </div>
                          </div>

                          <div className="chapter-nav-grid" role="list" aria-label="Detected Book Chapters">
                            <button
                              type="button"
                              role="listitem"
                              className={`chapter-card ${activeSectionIdx === null ? 'active' : ''}`}
                              onClick={() => {
                                setActiveSectionIdx(null);
                                setChapterReview(null);
                                setManuscriptSelection({ start: 0, end: 0, text: '' });
                              }}
                            >
                              <span className="chapter-card-num">ALL</span>
                              <span className="chapter-card-body">
                                <span className="chapter-card-heading">Full Manuscript</span>
                                <span className="chapter-card-meta">
                                  <span>{manuscriptWordCount.toLocaleString()} words</span>
                                  {activeSectionIdx === null && <span className="pill ok" style={{ padding: '1px 6px', fontSize: 12 }}>ACTIVE</span>}
                                </span>
                              </span>
                            </button>
                            {analysis.sections.map((sec, idx) => {
                              const isCurrent = activeSectionIdx === idx;
                              const isPresetHeading = isPresetPlaceholder(sec.heading);
                              return (
                                <button
                                  key={`${sec.heading}-${idx}`}
                                  type="button"
                                  role="listitem"
                                  className={`chapter-card ${isCurrent ? 'active' : ''} ${isPresetHeading ? 'preset-card' : ''}`}
                                  onClick={() => {
                                    setActiveSectionIdx(idx);
                                    setChapterRenameInput(isPresetHeading ? '' : sec.heading);
                                    setChapterReview(null);
                                    setManuscriptSelection({ start: 0, end: 0, text: '' });
                                  }}
                                >
                                  <span className="chapter-card-num">
                                    {String(idx + 1).padStart(2, '0')}
                                  </span>
                                  <span className="chapter-card-body">
                                    <span className="chapter-card-heading" title={sec.heading}>
                                      {sec.heading}
                                    </span>
                                    <span className="chapter-card-meta">
                                      <span>{sec.wordCount.toLocaleString()}w</span>
                                      {isPresetHeading && !isCurrent && (
                                        <span className="pill amber" style={{ padding: '1px 6px', fontSize: 12 }}>
                                          PRESET
                                        </span>
                                      )}
                                      {isCurrent && (
                                        <span className="pill ok" style={{ padding: '1px 6px', fontSize: 12 }}>
                                          EDITING
                                        </span>
                                      )}
                                    </span>
                                  </span>
                                </button>
                              );
                            })}
                          </div>
                        </div>
                      )}

                      {manuscriptSelection.text.trim() && (
                        <div className="inline-assist-bar active">
                          <span style={{ fontSize: 13, fontWeight: 600 }}>
                            Selected {manuscriptSelection.text.trim().split(/\s+/).length} word(s) — Editorial Assist:
                          </span>
                          <div className="hero-actions">
                            <button
                              type="button"
                              className="btn-primary"
                              disabled={busy}
                              onClick={() => void handleInlineAssist('rewrite')}
                            >
                              Help Me Rewrite This Part
                            </button>
                            <button
                              type="button"
                              className="btn-secondary"
                              disabled={busy}
                              onClick={() => void handleInlineAssist('continuity')}
                            >
                              Check Continuity
                            </button>
                            <button
                              type="button"
                              className="btn-secondary"
                              disabled={busy}
                              onClick={() => void handleInlineAssist('flow')}
                            >
                              Tighten Flow
                            </button>
                            <button
                              type="button"
                              className="btn-secondary"
                              disabled={busy}
                              onClick={() => void handlePasteRewriteIntoSelection()}
                            >
                              Paste Rewrite Here
                            </button>
                          </div>
                        </div>
                      )}

                      <RichWritingDesk
                        projectId={draft.projectId}
                        chapterHeading={activeChapterHeading}
                        chapterKey={activeChapterKey}
                        trimSize={draft.paperback?.trimSize ?? '6 x 9 in'}
                        plainText={displayedEditorText}
                        richHtml={displayedRichHtml}
                        wordCount={
                          displayedEditorText.trim()
                            ? displayedEditorText.trim().split(/\s+/).length
                            : 0
                        }
                        autoSaveState={autoSaveState}
                        busy={busy}
                        isLightTheme={theme === 'paper'}
                        onToggleLightTheme={() => setTheme((curr) => (curr === 'paper' ? 'dark' : 'paper'))}
                        craftPreferences={draft.craftPreferences ?? DEFAULT_CRAFT_PREFS}
                        preFlight={analysis?.preFlight ?? null}
                        snapshots={draft.revisionSnapshots ?? []}
                        chapterReview={chapterReview}
                        onContentChange={handleRichContentChange}
                        onSelectionChange={handleRichSelectionChange}
                        onInlineAssist={(mode) => void handleInlineAssist(mode)}
                        onUpdateCraftPreferences={handleUpdateCraftPreferences}
                        onReviewChapter={handleReviewChapter}
                        onApplyPatchOp={handleApplyPatchOp}
                        onDismissPatchOp={handleDismissPatchOp}
                        onCreateSnapshot={handleCreateSnapshot}
                        onRestoreSnapshot={handleRestoreSnapshot}
                        onExportRtf={() => handleExportRichFormat('/api/manuscript/export-rtf', 'Rich Text (.rtf)')}
                        onExportPdf={() => handleExportRichFormat('/api/manuscript/export-pdf', 'Print-Ready PDF')}
                        onExportEpub={handleExportEpub}
                        onExportHtml={() => handleExportRichFormat('/api/manuscript/export-html', 'Standalone HTML')}
                        onExportMarkdown={() => handleExportRichFormat('/api/manuscript/export-md', 'Markdown (.md)')}
                        epubTheme={epubTheme}
                        onChangeEpubTheme={setEpubTheme}
                        onSaveManuscript={handleSaveManuscript}
                      />
                    </div>

                    {/* Auto-Fill Blurb, Keywords & Story Bible Suggestions from Manuscript */}
                    {analysis && analysis.blurbOptions.length > 0 && (
                      <div className="editorial-card">
                        <h2 className="editorial-card-title">
                          Smart Auto-Fill Suggestions from Your Manuscript
                        </h2>
                        <p className="editorial-card-sub">
                          Pick a blurb style or apply extracted keywords &amp; character names in
                          one click before heading to Amazon KDP.
                        </p>
                        <div className="catalog-grid">
                          {analysis.blurbOptions.map((opt) => (
                            <div key={opt.style} className="catalog-card" style={{ cursor: 'default' }}>
                              <span className="pill accent" style={{ alignSelf: 'flex-start' }}>
                                {opt.label}
                              </span>
                              <span className="catalog-card-summary">
                                {opt.blurbHtml.replace(/<[^>]+>/g, ' ').trim()}
                              </span>
                              <button
                                type="button"
                                className="btn-secondary"
                                style={{ marginTop: 'auto' }}
                                onClick={() => {
                                  setDraft({
                                    ...draft,
                                    metadata: { ...draft.metadata, descriptionHtml: opt.blurbHtml },
                                  });
                                  setNotice({
                                    text: `Applied "${opt.label}" blurb to Tab 1 Details. Click Save Draft to keep it.`,
                                  });
                                }}
                              >
                                Use This Blurb
                              </button>
                            </div>
                          ))}
                        </div>

                        {analysis.suggestedKeywords.length > 0 && (
                          <div className="inline-assist-bar">
                            <span style={{ fontSize: 13 }}>
                              <strong>Suggested Keywords:</strong>{' '}
                              {analysis.suggestedKeywords.join(', ')}
                            </span>
                            <button
                              type="button"
                              className="btn-secondary"
                              onClick={() => {
                                const merged = Array.from(
                                  new Set([
                                    ...keywordsText
                                      .split(',')
                                      .map((k) => k.trim())
                                      .filter(Boolean),
                                    ...analysis.suggestedKeywords,
                                  ])
                                ).slice(0, 7);
                                setKeywordsText(merged.join(', '));
                                setNotice({
                                  text: 'Autofilled suggested keywords into Tab 1 Details.',
                                });
                              }}
                            >
                              Apply Keywords to Details
                            </button>
                          </div>
                        )}

                        {analysis.candidateNames.length > 0 && (
                          <div className="pill-row" style={{ marginTop: 8 }}>
                            <span className="pill violet">Detected Names / Places:</span>
                            {analysis.candidateNames.map((name) => (
                              <button
                                key={name}
                                type="button"
                                className="btn-secondary"
                                style={{ padding: '4px 10px', fontSize: 12 }}
                                onClick={() => {
                                  if (
                                    (draft.storyBible ?? []).some(
                                      (e) => e.name.toLowerCase() === name.toLowerCase()
                                    )
                                  ) {
                                    setNotice({ text: `"${name}" is already in Cast & Continuity.` });
                                    return;
                                  }
                                  setDraft({
                                    ...draft,
                                    storyBible: [
                                      ...(draft.storyBible ?? []),
                                      {
                                        id: crypto.randomUUID(),
                                        kind: 'Character',
                                        name,
                                        role: 'Detected from manuscript',
                                        disposition: '',
                                        notes: '',
                                      },
                                    ],
                                  });
                                  setNotice({ text: `Added "${name}" to Cast & Continuity.` });
                                }}
                              >
                                + {name}
                              </button>
                            ))}
                          </div>
                        )}
                      </div>
                    )}
                  </>
                )}

                {editorTab === 'pricing' && (
                  <>
                  <div className="editorial-card">
                    <div className="hero-top">
                      <div>
                        <h2 className="editorial-card-title">
                          KDP Print Geometry &amp; Pre-Upload Preflight
                        </h2>
                        <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                          Deterministic Amazon KDP paperback spine, gutter margin, 300 DPI full-wrap cover
                          calculator, and pre-upload readiness check.
                        </p>
                      </div>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={busy}
                        onClick={() => void handleRunPreflight()}
                      >
                        Run KDP Preflight Check
                      </button>
                    </div>
                    {preflightReport && (
                      <div style={{ marginTop: 12 }}>
                        <div className="pill-row" style={{ marginBottom: 10 }}>
                          <span className={`pill ${preflightReport.readyForKdpDraft ? 'ok' : 'amber'}`}>
                            {preflightReport.readyForKdpDraft ? 'PREFLIGHT READY' : `${preflightReport.failCount} ITEM(S) TO FIX`}
                          </span>
                          <span className="pill">
                            Est. {preflightReport.geometry.estimatedPages} pages ({preflightReport.geometry.trimSize})
                          </span>
                          <span className="pill">
                            Spine: {preflightReport.geometry.spineWidthInches.toFixed(3)}&quot; ({preflightReport.geometry.spineWidthMm.toFixed(1)} mm)
                          </span>
                          <span className="pill">
                            Full Wrap (300 DPI): {preflightReport.geometry.fullCoverWidthPx300Dpi}×{preflightReport.geometry.fullCoverHeightPx300Dpi}px
                          </span>
                          <span className="pill">
                            Inside Gutter: {preflightReport.geometry.insideGutterMarginInches.toFixed(3)}&quot;
                          </span>
                        </div>
                        <div style={{ display: 'flex', flexDirection: 'column', gap: 6 }}>
                          {preflightReport.items.map((item) => (
                            <div
                              key={item.check}
                              style={{
                                display: 'flex',
                                justifyContent: 'space-between',
                                gap: 12,
                                padding: '8px 10px',
                                borderRadius: 6,
                                background: 'var(--bg-input)',
                                border: '1px solid var(--border)',
                                fontSize: 13,
                              }}
                            >
                              <strong>{item.check}</strong>
                              <span style={{ color: 'var(--text-secondary)', textAlign: 'right' }}>
                                [{item.status.toUpperCase()}] {item.detail}
                              </span>
                            </div>
                          ))}
                        </div>
                      </div>
                    )}
                  </div>

                  <div className="editorial-card">
                    <h2 className="editorial-card-title">Pricing, Royalties &amp; Amazon KDP Run</h2>
                    <p className="editorial-card-sub">
                      Amazon KDP has no sandbox. Automated runs always stop safely at{' '}
                      <strong>Save as Draft</strong> and leave Chrome open for your visual review.
                    </p>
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
                          <option value="70">70% Royalty (£1.99–£9.99)</option>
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
                      <div className="field full">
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
                      </div>
                    </div>

                    <div className="royalty-box">
                      <div>
                        <strong>Estimated Royalty per Sale</strong>
                        <p className="editorial-card-sub" style={{ margin: '2px 0 0' }}>
                          {draft.pricing.royaltyPlan}% plan on {draft.pricing.marketplace} (before
                          small delivery fee on 70% eBook downloads)
                        </p>
                      </div>
                      <div className="royalty-value">£{estimatedRoyaltyGbp.toFixed(2)}</div>
                    </div>

                    <div className="inline-assist-bar" style={{ marginTop: 16 }}>
                      <div>
                        <strong style={{ fontSize: 13 }}>Pre-Submission Final Editorial Pass</strong>
                        <p className="editorial-card-sub" style={{ margin: '2px 0 0' }}>
                          Send your opening, closing, blurb &amp; Cast &amp; Continuity notes to
                          Gemini Editor for a final pass before filling KDP.
                        </p>
                      </div>
                      <div className="hero-actions">
                        <button
                          type="button"
                          className="btn-secondary"
                          disabled={busy}
                          onClick={() => void handleFinalEditorialPass()}
                        >
                          Run Final Editorial Pass (Gemini)
                        </button>
                        <button
                          type="button"
                          className="btn-secondary"
                          onClick={() =>
                            setDraft({
                              ...draft,
                              finalEditorialPassCompleted: !draft.finalEditorialPassCompleted,
                            })
                          }
                        >
                          {draft.finalEditorialPassCompleted
                            ? 'Editorial Pass Marked Complete ✓'
                            : 'Mark Editorial Pass Complete'}
                        </button>
                      </div>
                    </div>

                    <div className="hero-actions" style={{ marginTop: 14 }}>
                      <button
                        type="button"
                        className="btn-primary"
                        disabled={busy}
                        onClick={() => void handleRunPipeline('live')}
                      >
                        Send Book to Amazon KDP (Open Tab &amp; Fill Draft)
                      </button>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={busy}
                        onClick={() => void handleInspectKdpDom()}
                      >
                        Open KDP Bookshelf &amp; Inspect Selectors
                      </button>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={busy}
                        onClick={() => void handleRunPipeline('simulate')}
                      >
                        Offline Check (No Browser)
                      </button>
                    </div>
                  </div>

                  {/* Amazon KDP Sales & Royalties Ingest */}
                  <div className="editorial-card">
                    <div
                      style={{
                        display: 'flex',
                        flexWrap: 'wrap',
                        justifyContent: 'space-between',
                        alignItems: 'center',
                        gap: 10,
                        marginBottom: 12,
                      }}
                    >
                      <div>
                        <h2 className="editorial-card-title">
                          Amazon KDP Sales &amp; Royalties Ingest
                        </h2>
                        <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                          Capture live sales directly from your logged-in KDP Reports dashboard or
                          import an official KDP CSV report.
                        </p>
                      </div>
                      <div className="hero-actions">
                        <button
                          type="button"
                          className="btn-primary"
                          disabled={busy}
                          onClick={() => void handleCaptureKdpSales()}
                        >
                          Capture Live Sales (KDP Reports)
                        </button>
                        <button
                          type="button"
                          className="btn-secondary"
                          disabled={busy}
                          onClick={() => void handleImportKdpSalesCsv()}
                        >
                          Import KDP CSV Report
                        </button>
                      </div>
                    </div>

                    {latestSales ? (
                      <>
                        <div className="pill-row" style={{ marginBottom: 10 }}>
                          <span className="pill ok">
                            Royalties: {latestSales.currency}
                            {Number(latestSales.totalEstimatedRoyalty || 0).toFixed(2)}
                          </span>
                          <span className="pill accent">
                            Units Ordered: {latestSales.totalUnitsOrdered.toLocaleString()}
                          </span>
                          <span className="pill violet">
                            KENP Read: {latestSales.totalKenpRead.toLocaleString()}
                          </span>
                          <span className="pill">Source: {latestSales.source}</span>
                        </div>
                        {latestSales.titles && latestSales.titles.length > 0 && (
                          <div className="checklist" style={{ marginBottom: 0 }}>
                            {latestSales.titles.slice(0, 8).map((row, idx) => (
                              <div key={idx} className="check-item">
                                <span>{row.title}</span>
                                <span className="check-ok">
                                  {row.unitsOrdered} units · {row.kenpRead.toLocaleString()} KENP ·{' '}
                                  {row.currency}
                                  {Number(row.estimatedRoyalty || 0).toFixed(2)}
                                </span>
                              </div>
                            ))}
                          </div>
                        )}
                      </>
                    ) : (
                      <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                        No KDP sales snapshot ingested yet. Click{' '}
                        <strong>Capture Live Sales (KDP Reports)</strong> or{' '}
                        <strong>Import KDP CSV Report</strong> above to track royalties here.
                      </p>
                    )}
                  </div>
                </>
                )}

                {editorTab === 'gemini' && (
                  <>
                    <div className="editorial-card">
                      <h2 className="editorial-card-title">
                        Suggested Browser Session Warmup (Single Window — No Separate Browsers)
                      </h2>
                      <p className="editorial-card-sub">
                        Choose whether to warm up 1 tab or multiple tabs inside one shared browser
                        window depending on what you want to do right now:
                      </p>
                      <div className="catalog-grid" style={{ marginBottom: 0 }}>
                        <button
                          type="button"
                          className="catalog-card"
                          disabled={busy}
                          onClick={() => void handleWarmupSession('write-1tab')}
                        >
                          <span className="pill ok" style={{ alignSelf: 'flex-start' }}>
                            1 TAB · WRITING
                          </span>
                          <span className="catalog-card-title">Writing &amp; Inline Editorial</span>
                          <span className="catalog-card-summary">
                            Warms up 1 Gemini Editorial tab loaded with your book &amp; Cast &amp;
                            Continuity notes for live inline rewrites.
                          </span>
                        </button>
                        <button
                          type="button"
                          className="catalog-card"
                          disabled={busy}
                          onClick={() => void handleWarmupSession('publish-2tab')}
                        >
                          <span className="pill amber" style={{ alignSelf: 'flex-start' }}>
                            2 TABS · PUBLISHING
                          </span>
                          <span className="catalog-card-title">Publish &amp; Blurb Session</span>
                          <span className="catalog-card-summary">
                            Warms up Gemini Partner + Amazon KDP Bookshelf as 2 tabs in one single
                            window.
                          </span>
                        </button>
                        <button
                          type="button"
                          className="catalog-card"
                          disabled={busy}
                          onClick={() => void handleWarmupSession('studio-3tab')}
                        >
                          <span className="pill violet" style={{ alignSelf: 'flex-start' }}>
                            3 TABS · FULL STUDIO
                          </span>
                          <span className="catalog-card-title">Editorial + Cover Art + KDP</span>
                          <span className="catalog-card-summary">
                            Warms up Editorial Gemini, Cover Art Gemini, and Amazon KDP in one
                            unified window.
                          </span>
                        </button>
                      </div>
                    </div>

                    <div className="editorial-card">
                    <div
                      style={{
                        display: 'flex',
                        flexWrap: 'wrap',
                        justifyContent: 'space-between',
                        alignItems: 'center',
                        gap: 10,
                        marginBottom: 12,
                      }}
                    >
                      <div>
                        <h2 className="editorial-card-title">
                          Gemini Browser Partner (gemini.google.com)
                        </h2>
                        <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                          Curated warmups, voice-preserving editorial checks, and Amazon KDP cover
                          art prompts — pre-filled with your book.
                        </p>
                      </div>
                      <div className="theme-pills">
                        {(['All', 'Warmup', 'Editorial', 'Cover Art'] as const).map((cat) => (
                          <button
                            key={cat}
                            type="button"
                            className={`theme-pill ${catalogFilter === cat ? 'active' : ''}`}
                            onClick={() => setCatalogFilter(cat)}
                          >
                            {cat}
                          </button>
                        ))}
                      </div>
                    </div>

                    <div className="catalog-grid">
                      {filteredCatalog.map((item) => (
                        <button
                          key={item.id}
                          type="button"
                          className={`catalog-card ${selectedPromptId === item.id ? 'selected' : ''}`}
                          onClick={() => void renderGeminiPrompt(item.id)}
                        >
                          <span className="pill violet" style={{ alignSelf: 'flex-start' }}>
                            {item.category}
                          </span>
                          <span className="catalog-card-title">{item.title}</span>
                          <span className="catalog-card-summary">{item.summary}</span>
                        </button>
                      ))}
                    </div>

                    <div className="grid-form">
                      <div className="field full">
                        <label htmlFor="gemini-excerpt">
                          Chapter Excerpt or Cover Scene Notes (Optional)
                        </label>
                        <textarea
                          id="gemini-excerpt"
                          value={excerptText}
                          onChange={(e) => {
                            const next = e.target.value;
                            setExcerptText(next);
                            void renderGeminiPrompt(selectedPromptId, draft, next);
                          }}
                          placeholder="Paste a chapter excerpt for continuity feedback, or describe the scene/mood you want Gemini to paint for your cover..."
                        />
                      </div>
                      <div className="field full">
                        <label htmlFor="gemini-rendered">Ready-to-Send Prompt for Gemini</label>
                        <textarea
                          id="gemini-rendered"
                          style={{ minHeight: 180 }}
                          value={renderedPrompt}
                          onChange={(e) => setRenderedPrompt(e.target.value)}
                        />
                      </div>
                    </div>

                    <div className="hero-actions" style={{ marginTop: 14 }}>
                      <button
                        type="button"
                        className="btn-primary"
                        disabled={busy || !renderedPrompt.trim()}
                        onClick={() => void handleOpenGeminiPartner()}
                      >
                        Open Gemini &amp; Prefill Prompt
                      </button>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={busy || !renderedPrompt.trim()}
                        onClick={() => void handleCaptureCoverFromGemini(false, renderedPrompt)}
                      >
                        Send &amp; Auto-Capture Cover Image
                      </button>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={busy}
                        onClick={() => void handleCaptureCoverFromGemini(true)}
                      >
                        Capture Latest Image from Gemini
                      </button>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={!renderedPrompt.trim()}
                        onClick={() => void handleCopyPrompt()}
                      >
                        Copy Prompt
                      </button>
                    </div>
                  </div>
                  </>
                )}

                {editorTab === 'bible' && (
                  <>
                    <div className="editorial-card">
                      <div
                        style={{
                          display: 'flex',
                          flexWrap: 'wrap',
                          justifyContent: 'space-between',
                          alignItems: 'center',
                          gap: 10,
                          marginBottom: 12,
                        }}
                      >
                        <div>
                          <h2 className="editorial-card-title">
                            Cast &amp; Continuity — Characters, Locations &amp; Backstory
                          </h2>
                          <p className="editorial-card-sub" style={{ marginBottom: 0 }}>
                            Auto-filled from your manuscript and automatically sent with every
                            Gemini continuity check or inline rewrite.
                          </p>
                        </div>
                        <div className="hero-actions">
                          <button
                            type="button"
                            className="btn-secondary"
                            disabled={busy || !manuscriptText.trim()}
                            onClick={() => void analyzeManuscript()}
                          >
                            Re-Scan from Manuscript
                          </button>
                          <div className="theme-pills">
                            {(['All', 'Character', 'Location', 'Plot Thread'] as const).map((k) => (
                              <button
                                key={k}
                                type="button"
                                className={`theme-pill ${bibleFilter === k ? 'active' : ''}`}
                                onClick={() => setBibleFilter(k)}
                              >
                                {k}
                              </button>
                            ))}
                          </div>
                        </div>
                      </div>

                      <input
                        type="text"
                        className="shelf-filter"
                        style={{ marginBottom: 12 }}
                        placeholder="Search characters, roles, locations, continuity notes..."
                        value={bibleSearch}
                        onChange={(e) => setBibleSearch(e.target.value)}
                      />

                      <div className="catalog-grid">
                        {(draft.storyBible ?? [])
                          .filter((entry) => bibleFilter === 'All' || entry.kind === bibleFilter)
                          .filter((entry) => {
                            const q = bibleSearch.trim().toLowerCase();
                            if (!q) return true;
                            return `${entry.name} ${entry.role} ${entry.disposition} ${entry.notes}`
                              .toLowerCase()
                              .includes(q);
                          })
                          .map((entry) => (
                            <div key={entry.id} className="catalog-card" style={{ cursor: 'default' }}>
                              <div
                                style={{
                                  display: 'flex',
                                  justifyContent: 'space-between',
                                  alignItems: 'center',
                                  gap: 6,
                                }}
                              >
                                <span
                                  className={`pill ${entry.kind === 'Character' ? 'ok' : entry.kind === 'Location' ? 'amber' : 'violet'}`}
                                >
                                  {entry.kind}
                                </span>
                                <button
                                  type="button"
                                  className="btn-danger"
                                  style={{ padding: '2px 8px' }}
                                  onClick={() =>
                                    setDraft({
                                      ...draft,
                                      storyBible: (draft.storyBible ?? []).filter(
                                        (e) => e.id !== entry.id
                                      ),
                                    })
                                  }
                                >
                                  Remove
                                </button>
                              </div>
                              <span className="catalog-card-title">{entry.name}</span>
                              {entry.role && (
                                <span className="editorial-card-sub" style={{ margin: 0 }}>
                                  {entry.role}
                                </span>
                              )}
                              {entry.disposition && (
                                <span className="catalog-card-summary">{entry.disposition}</span>
                              )}
                              {entry.notes && (
                                <span
                                  className="catalog-card-summary"
                                  style={{ color: 'var(--text-primary)' }}
                                >
                                  {entry.notes}
                                </span>
                              )}
                            </div>
                          ))}
                      </div>
                    </div>

                    <div className="editorial-card">
                      <h2 className="editorial-card-title">Add Cast &amp; Continuity Entry</h2>
                      <div className="grid-form">
                        <div className="field">
                          <label htmlFor="sb-kind">Category</label>
                          <select
                            id="sb-kind"
                            value={newBibleEntry.kind}
                            onChange={(e) =>
                              setNewBibleEntry({ ...newBibleEntry, kind: e.target.value })
                            }
                          >
                            <option value="Character">Character</option>
                            <option value="Location">Location</option>
                            <option value="Plot Thread">Plot Thread</option>
                          </select>
                        </div>
                        <div className="field">
                          <label htmlFor="sb-name">Name</label>
                          <input
                            id="sb-name"
                            placeholder="e.g. Inspector Hargrave"
                            value={newBibleEntry.name}
                            onChange={(e) =>
                              setNewBibleEntry({ ...newBibleEntry, name: e.target.value })
                            }
                          />
                        </div>
                        <div className="field">
                          <label htmlFor="sb-role">Role / Significance</label>
                          <input
                            id="sb-role"
                            placeholder="e.g. Retired Detective"
                            value={newBibleEntry.role}
                            onChange={(e) =>
                              setNewBibleEntry({ ...newBibleEntry, role: e.target.value })
                            }
                          />
                        </div>
                        <div className="field">
                          <label htmlFor="sb-disp">Traits / Disposition</label>
                          <input
                            id="sb-disp"
                            placeholder="e.g. Dry-witted, patient, hates shortcuts"
                            value={newBibleEntry.disposition}
                            onChange={(e) =>
                              setNewBibleEntry({ ...newBibleEntry, disposition: e.target.value })
                            }
                          />
                        </div>
                        <div className="field full">
                          <label htmlFor="sb-notes">Continuity Notes &amp; Key Facts</label>
                          <textarea
                            id="sb-notes"
                            placeholder="Key facts, timeline anchors, relationships, or details Gemini should verify..."
                            value={newBibleEntry.notes}
                            onChange={(e) =>
                              setNewBibleEntry({ ...newBibleEntry, notes: e.target.value })
                            }
                          />
                        </div>
                      </div>
                      <div className="hero-actions" style={{ marginTop: 12 }}>
                        <button
                          type="button"
                          className="btn-primary"
                          disabled={!newBibleEntry.name.trim()}
                          onClick={() => {
                            const entry: StoryBibleEntry = {
                              id: crypto.randomUUID(),
                              kind: newBibleEntry.kind,
                              name: newBibleEntry.name.trim(),
                              role: newBibleEntry.role.trim(),
                              disposition: newBibleEntry.disposition.trim(),
                              notes: newBibleEntry.notes.trim(),
                            };
                            setDraft({
                              ...draft,
                              storyBible: [...(draft.storyBible ?? []), entry],
                            });
                            setNewBibleEntry({
                              kind: newBibleEntry.kind,
                              name: '',
                              role: '',
                              disposition: '',
                              notes: '',
                            });
                            setNotice({
                              text: `Added "${entry.name}" to Cast & Continuity. Click Save Draft to persist.`,
                            });
                          }}
                        >
                          + Add to Cast &amp; Continuity
                        </button>
                      </div>
                    </div>
                  </>
                )}
              </div>
            </>
          )}
        </main>

        {/* RIGHT INSPECTOR — LIVE COVER, READINESS & PLAYWRIGHT LOG */}
        <aside className="pane inspector-pane">
          <div className="pane-header">
            <span className="pane-label">Cover &amp; KDP Status</span>
            {draft && (
              <button
                type="button"
                className="btn-danger"
                disabled={busy}
                onClick={() => void handleDeleteProject(draft.projectId)}
              >
                Delete Book
              </button>
            )}
          </div>
          <div className="pane-scroll">
            <div className="cover-stage">
              {draft && coverInfo?.exists && draft.assets.coverPath.trim() ? (
                draft.assets.coverPath.trim().toLowerCase().endsWith('.pdf') ? (
                  <div className="cover-placeholder">
                    <span className="pill ok" style={{ alignSelf: 'center' }}>
                      PRINT-READY PDF COVER
                    </span>
                    <div className="cover-placeholder-title">
                      {coverInfo.fileName}
                    </div>
                    <div className="cover-placeholder-author">
                      {Math.max(1, Math.round(coverInfo.sizeBytes / 1024))} KB · Ready for KDP Paperback Print Upload
                    </div>
                  </div>
                ) : (
                  <img
                    className="cover-img"
                    src={`/api/system/image-preview?path=${encodeURIComponent(draft.assets.coverPath.trim())}`}
                    alt="Book cover preview"
                    onLoad={(e) => {
                      const img = e.currentTarget;
                      setCoverDims({ w: img.naturalWidth, h: img.naturalHeight });
                    }}
                  />
                )
              ) : (
                <div className="cover-placeholder">
                  <span className="pill accent" style={{ alignSelf: 'center' }}>
                    {draft?.format === 'paperback' ? 'PAPERBACK' : 'KINDLE EBOOK'}
                  </span>
                  <div className="cover-placeholder-title">
                    {draft?.metadata.title || 'Your Book Title'}
                  </div>
                  <div className="cover-placeholder-author">
                    {draft ? authorDisplay : 'DTW Book Publisher'}
                  </div>
                </div>
              )}
              {coverDims && (
                <span className="editorial-card-sub" style={{ margin: '8px 0 0' }}>
                  {coverDims.w} × {coverDims.h} px
                </span>
              )}
            </div>

            {draft && (
              <div className="checklist">
                <div className="check-item">
                  <span>Title &amp; Author</span>
                  <span
                    className={
                      draft.metadata.title.trim() && draft.metadata.authorLastName.trim()
                        ? 'check-ok'
                        : 'check-pending'
                    }
                  >
                    {draft.metadata.title.trim() && draft.metadata.authorLastName.trim()
                      ? 'READY'
                      : 'PENDING'}
                  </span>
                </div>
                <div className="check-item">
                  <span>Manuscript File</span>
                  <span className={manuscriptInfo?.exists ? 'check-ok' : 'check-pending'}>
                    {manuscriptInfo?.exists ? 'ATTACHED' : 'MISSING'}
                  </span>
                </div>
                <div className="check-item">
                  <span>Cover Artwork</span>
                  <span className={coverInfo?.exists ? 'check-ok' : 'check-pending'}>
                    {coverInfo?.exists ? 'ATTACHED' : 'MISSING'}
                  </span>
                </div>
                <div className="check-item">
                  <span>Final Editorial Pass</span>
                  <span className={draft.finalEditorialPassCompleted ? 'check-ok' : 'check-pending'}>
                    {draft.finalEditorialPassCompleted ? 'COMPLETE' : 'RECOMMENDED'}
                  </span>
                </div>
                <div className="check-item">
                  <span>KDP Hard-Stop Guard</span>
                  <span className="check-ok">ACTIVE</span>
                </div>
              </div>
            )}

            <div className="pane-label" style={{ margin: '8px 0 6px' }}>
              Publishing Activity &amp; Guard Log
            </div>
            <div className="log-box">
              {logs.map((entry, idx) => (
                <div key={idx} className={`log-line ${entry.isGuardEvent ? 'guard' : ''}`}>
                  [{entry.stage}] {entry.message}
                </div>
              ))}
            </div>
          </div>
        </aside>
      </div>
    </div>
  );
}
