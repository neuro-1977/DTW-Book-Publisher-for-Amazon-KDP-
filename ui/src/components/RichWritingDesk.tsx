import React, { useEffect, useMemo, useRef, useState } from 'react';

export interface AuthorCraftMemory {
  spellingVariant: string;
  intentionalWords: string[];
  styleNotes: string;
  preferredAiProvider: string;
}

export interface LivingCastEntry {
  name: string;
  kind: string;
  totalMentions: number;
  chapters: number[];
  possibleDuplicateOf: string;
  firstContext: string;
}

export interface PreFlightIssue {
  category: string;
  severity: string;
  location: string;
  detail: string;
}

export interface DeterministicPreFlightReport {
  totalIssues: number;
  overlapCount: number;
  openingStemCount: number;
  orphanOrStrayCount: number;
  castConsistencyCount: number;
  issues: PreFlightIssue[];
  livingCast: LivingCastEntry[];
}

export interface ChapterRevisionSnapshot {
  snapshotId: string;
  createdAtUtc: string;
  chapterHeading: string;
  note: string;
  content: string;
  contentHtml: string;
  wordCount: number;
}

export interface EditorialPatchOp {
  id: string;
  op: string;
  anchor: string;
  suggestion: string;
  reason: string;
  status: string;
}

export interface ChapterReviewState {
  fromCache: boolean;
  chapterKey: string;
  sectionSha256: string;
  verdict: string;
  provider: string;
  message: string;
  patchOps: EditorialPatchOp[];
}

interface RichWritingDeskProps {
  projectId: string;
  chapterHeading: string;
  chapterKey: string;
  trimSize: string;
  plainText: string;
  richHtml: string;
  wordCount: number;
  autoSaveState: 'idle' | 'saving' | 'saved';
  busy: boolean;
  isLightTheme: boolean;
  onToggleLightTheme: () => void;
  craftPreferences: AuthorCraftMemory;
  preFlight: DeterministicPreFlightReport | null;
  snapshots: ChapterRevisionSnapshot[];
  chapterReview: ChapterReviewState | null;
  onContentChange: (nextPlain: string, nextHtml: string) => void;
  onSelectionChange: (selectedText: string) => void;
  onInlineAssist?: (mode: 'rewrite' | 'continuity' | 'flow') => void;
  onUpdateCraftPreferences: (next: AuthorCraftMemory) => void;
  onReviewChapter: (provider: string, forceRefresh: boolean) => Promise<void>;
  onApplyPatchOp: (op: EditorialPatchOp) => Promise<void>;
  onDismissPatchOp: (op: EditorialPatchOp) => Promise<void>;
  onCreateSnapshot: (note: string, silent?: boolean) => Promise<void>;
  onRestoreSnapshot: (snapshotId: string) => Promise<void>;
  onExportRtf: () => Promise<void>;
  onExportPdf: () => Promise<void>;
  onExportEpub: () => Promise<void>;
  onExportHtml: () => Promise<void>;
  onExportMarkdown: () => Promise<void>;
  epubTheme: 'classic' | 'modern' | 'cozy';
  onChangeEpubTheme: (theme: 'classic' | 'modern' | 'cozy') => void;
  onSaveManuscript: () => Promise<void>;
}

interface SlashCommandItem {
  id: string;
  command: string;
  label: string;
  hint: string;
}

const SLASH_COMMANDS: SlashCommandItem[] = [
  { id: 'h1', command: '/h1', label: 'Chapter Heading', hint: 'H1' },
  { id: 'h2', command: '/h2', label: 'Section Heading', hint: 'H2' },
  { id: 'h3', command: '/h3', label: 'Subheading', hint: 'H3' },
  { id: 'bullet', command: '/bullet', label: 'Bulleted List', hint: '• List' },
  { id: 'number', command: '/number', label: 'Numbered List', hint: '1. List' },
  { id: 'todo', command: '/todo', label: 'Task Checklist', hint: '☐ Check' },
  { id: 'quote', command: '/quote', label: 'Blockquote / Letter', hint: '“Quote”' },
  { id: 'divider', command: '/divider', label: 'Scene Break', hint: '* * *' },
  { id: 'page', command: '/page', label: 'Page Break', hint: 'New Page' },
  { id: 'table', command: '/table', label: 'Simple Table (2×3)', hint: 'Table' },
  { id: 'code', command: '/code', label: 'Monospace / Code Block', hint: '</>' },
  { id: 'image', command: '/image', label: 'Insert Local Image', hint: 'Image' },
];

function estimatePaperbackPages(words: number, trimSize: string): number {
  if (words <= 0) return 0;
  const lower = (trimSize || '').toLowerCase();
  const wpp = lower.startsWith('5 x 8') ? 215 : lower.startsWith('5.5 x 8.5') ? 245 : 275;
  const raw = Math.ceil(words / wpp) + 6;
  return Math.max(24, raw % 2 === 0 ? raw : raw + 1);
}

function escapeHtml(raw: string): string {
  return raw
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function plainToSimpleHtml(text: string): string {
  if (!text.trim()) return '<p><br/></p>';
  return text
    .replace(/\r\n/g, '\n')
    .split(/\n{2,}/)
    .map((p) => {
      const t = p.trim();
      if (t === '* * *' || t === '***' || t === '---') {
        return '<hr class="scene-break"/>';
      }
      if (t === '[PAGE BREAK]') {
        return '<div class="page-break" data-page-break="true"></div>';
      }
      return `<p>${escapeHtml(t).replace(/\n/g, '<br/>')}</p>`;
    })
    .join('\n');
}

function extractPlainFromDom(root: HTMLElement): string {
  const parts: string[] = [];
  const children = Array.from(root.childNodes);
  for (const node of children) {
    if (node.nodeType === Node.TEXT_NODE) {
      const t = (node.textContent || '').trim();
      if (t) parts.push(t);
      continue;
    }
    if (node.nodeType !== Node.ELEMENT_NODE) continue;
    const el = node as HTMLElement;
    const tag = el.tagName.toLowerCase();
    if (tag === 'hr') {
      parts.push('* * *');
    } else if (el.classList.contains('page-break') || el.dataset.pageBreak === 'true') {
      parts.push('[PAGE BREAK]');
    } else if (tag === 'ul') {
      const items = Array.from(el.querySelectorAll('li'))
        .map((li) => `• ${(li.innerText || '').trim()}`)
        .filter((s) => s.length > 2);
      if (items.length > 0) parts.push(items.join('\n'));
    } else if (tag === 'ol') {
      const items = Array.from(el.querySelectorAll('li'))
        .map((li, i) => `${i + 1}. ${(li.innerText || '').trim()}`)
        .filter((s) => s.length > 3);
      if (items.length > 0) parts.push(items.join('\n'));
    } else if (tag === 'figure') {
      const cap = (el.querySelector('figcaption')?.innerText || '').trim();
      if (cap) parts.push(cap);
    } else {
      const t = (el.innerText || '').trim();
      if (t) parts.push(t);
    }
  }
  return parts.join('\n\n');
}

export default function RichWritingDesk(props: RichWritingDeskProps) {
  const editorRef = useRef<HTMLDivElement | null>(null);
  const imageInputRef = useRef<HTMLInputElement | null>(null);
  const lastSyncedHtmlRef = useRef<string>('');
  const lastAutoSnapTextRef = useRef<string>(props.plainText);
  const typingQuietTimerRef = useRef<number | null>(null);

  // Writing comfort & minimal chrome state
  const [fontFamily, setFontFamily] = useState<'serif' | 'sans' | 'classic'>('classic');
  const [fontSizePx, setFontSizePx] = useState<number>(17);
  const [spellCheckOn, setSpellCheckOn] = useState<boolean>(true);
  const [focusMode, setFocusMode] = useState<boolean>(false);
  const [typingQuiet, setTypingQuiet] = useState<boolean>(false);
  const [showFileMenu, setShowFileMenu] = useState<boolean>(false);
  const [showStudioTools, setShowStudioTools] = useState<boolean>(false);

  // Collapsible drawers
  const [showFindReplace, setShowFindReplace] = useState<boolean>(false);
  const [findQuery, setFindQuery] = useState<string>('');
  const [replaceQuery, setReplaceQuery] = useState<string>('');
  const [findStatus, setFindStatus] = useState<string>('');
  const [showTimeMachine, setShowTimeMachine] = useState<boolean>(false);
  const [showStyleRules, setShowStyleRules] = useState<boolean>(false);
  const [showPreFlight, setShowPreFlight] = useState<boolean>(false);
  const [intentionalInput, setIntentionalInput] = useState<string>(
    (props.craftPreferences.intentionalWords || []).join(', ')
  );

  // Contextual Floating Selection Bubble Toolbar
  const [bubblePos, setBubblePos] = useState<{ top: number; left: number; visible: boolean }>({
    top: 0,
    left: 0,
    visible: false,
  });

  // Inline / Slash Command Menu
  const [slashMenu, setSlashMenu] = useState<{
    open: boolean;
    top: number;
    left: number;
    query: string;
    selectedIdx: number;
  }>({ open: false, top: 0, left: 0, query: '', selectedIdx: 0 });

  // Smart Paste Undo ("Keep original formatting")
  const [pasteUndo, setPasteUndo] = useState<{
    beforeHtml: string;
    rawHtml: string;
  } | null>(null);
  const pasteTimerRef = useRef<number | null>(null);

  // Drag-and-drop & click-to-resize image state
  const [dragOver, setDragOver] = useState<boolean>(false);
  const [selectedImg, setSelectedImg] = useState<HTMLImageElement | null>(null);
  const [imgRect, setImgRect] = useState<DOMRect | null>(null);
  const resizeDragRef = useRef<{
    startX: number;
    startWidth: number;
    img: HTMLImageElement;
  } | null>(null);

  // Offline Read Chapter Aloud (native Windows Speech API)
  const [speechSupported] = useState<boolean>(
    () => typeof window !== 'undefined' && 'speechSynthesis' in window
  );
  const [voices, setVoices] = useState<SpeechSynthesisVoice[]>([]);
  const [selectedVoiceUri, setSelectedVoiceUri] = useState<string>('');
  const [speechRate, setSpeechRate] = useState<number>(1.0);
  const [isSpeaking, setIsSpeaking] = useState<boolean>(false);
  const [isPaused, setIsPaused] = useState<boolean>(false);
  const [activeParaIndex, setActiveParaIndex] = useState<number>(-1);
  const speechAbortRef = useRef<boolean>(false);

  const estimatedPages = useMemo(
    () => estimatePaperbackPages(props.wordCount, props.trimSize),
    [props.wordCount, props.trimSize]
  );

  const readingMinutes = useMemo(
    () => (props.wordCount <= 0 ? 0 : Math.max(1, Math.ceil(props.wordCount / 225))),
    [props.wordCount]
  );

  const charCount = props.plainText.length;

  const filteredSlashCommands = useMemo(() => {
    const q = slashMenu.query.trim().toLowerCase();
    if (!q) return SLASH_COMMANDS;
    return SLASH_COMMANDS.filter(
      (c) =>
        c.command.toLowerCase().includes(q) ||
        c.label.toLowerCase().includes(q) ||
        c.hint.toLowerCase().includes(q)
    );
  }, [slashMenu.query]);

  useEffect(() => {
    setIntentionalInput((props.craftPreferences.intentionalWords || []).join(', '));
  }, [props.craftPreferences.intentionalWords]);

  // Sync external richHtml / plainText changes into contentEditable cleanly
  useEffect(() => {
    const el = editorRef.current;
    if (!el) return;
    const incomingHtml =
      props.richHtml && props.richHtml.trim().length > 0
        ? props.richHtml
        : plainToSimpleHtml(props.plainText);
    if (incomingHtml !== lastSyncedHtmlRef.current) {
      el.innerHTML = incomingHtml;
      lastSyncedHtmlRef.current = incomingHtml;
    }
  }, [props.richHtml, props.plainText, props.chapterKey]);

  // Silent automatic timestamped local snapshot every 2 minutes when edits occurred
  useEffect(() => {
    const timer = window.setInterval(() => {
      const current = props.plainText;
      if (current.trim().length > 0 && current !== lastAutoSnapTextRef.current) {
        lastAutoSnapTextRef.current = current;
        void props.onCreateSnapshot(`Auto-snapshot — ${props.chapterHeading}`, true);
      }
    }, 120_000);
    return () => window.clearInterval(timer);
  }, [props.plainText, props.chapterHeading, props.onCreateSnapshot]);

  // Close menus on Esc or outside click
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setShowFileMenu(false);
        setSlashMenu((s) => (s.open ? { ...s, open: false } : s));
        setBubblePos((b) => (b.visible ? { ...b, visible: false } : b));
        setSelectedImg(null);
        if (focusMode) setFocusMode(false);
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [focusMode]);

  // Smooth corner drag-resize for selected inline images
  useEffect(() => {
    const onMouseMove = (e: MouseEvent) => {
      const drag = resizeDragRef.current;
      if (!drag) return;
      const dx = e.clientX - drag.startX;
      const nextWidth = Math.max(96, Math.min(760, Math.round(drag.startWidth + dx)));
      drag.img.style.width = `${nextWidth}px`;
      setImgRect(drag.img.getBoundingClientRect());
    };
    const onMouseUp = () => {
      if (!resizeDragRef.current) return;
      resizeDragRef.current = null;
      emitCurrentContent();
    };
    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mouseup', onMouseUp);
    return () => {
      window.removeEventListener('mousemove', onMouseMove);
      window.removeEventListener('mouseup', onMouseUp);
    };
  }, []);

  // Load offline Windows voices
  useEffect(() => {
    if (!speechSupported) return;
    const loadVoices = () => {
      const list = window.speechSynthesis.getVoices();
      const english = list.filter((v) => v.lang.toLowerCase().startsWith('en'));
      const pool = english.length > 0 ? english : list;
      setVoices(pool);
      if (pool.length > 0 && !selectedVoiceUri) {
        const uk = pool.find((v) => v.lang.toLowerCase().includes('gb')) || pool[0];
        setSelectedVoiceUri(uk.voiceURI);
      }
    };
    loadVoices();
    window.speechSynthesis.onvoiceschanged = loadVoices;
    return () => {
      speechAbortRef.current = true;
      try {
        window.speechSynthesis.cancel();
      } catch {
        /* ignore */
      }
    };
  }, [speechSupported, selectedVoiceUri]);

  // Highlight active spoken paragraph
  useEffect(() => {
    const el = editorRef.current;
    if (!el) return;
    const paras = Array.from(el.querySelectorAll('p, h1, h2, h3, blockquote, li'));
    paras.forEach((p, idx) => {
      if (idx === activeParaIndex) {
        p.classList.add('read-aloud-active');
        p.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
      } else {
        p.classList.remove('read-aloud-active');
      }
    });
  }, [activeParaIndex]);

  function markTypingQuiet() {
    setTypingQuiet(true);
    if (typingQuietTimerRef.current) window.clearTimeout(typingQuietTimerRef.current);
    typingQuietTimerRef.current = window.setTimeout(() => setTypingQuiet(false), 3200);
  }

  function updateFocusActiveBlock() {
    const el = editorRef.current;
    if (!el) return;
    const blocks = Array.from(el.children);
    blocks.forEach((b) => b.classList.remove('focus-active'));
    if (!focusMode) return;
    const sel = window.getSelection();
    if (!sel || !sel.anchorNode || !el.contains(sel.anchorNode)) {
      if (blocks[0]) blocks[0].classList.add('focus-active');
      return;
    }
    let node: Node | null = sel.anchorNode;
    while (node && node.parentNode !== el) {
      node = node.parentNode;
    }
    if (node && node instanceof HTMLElement) {
      node.classList.add('focus-active');
    }
  }

  useEffect(() => {
    updateFocusActiveBlock();
  }, [focusMode]);

  function emitCurrentContent() {
    const el = editorRef.current;
    if (!el) return;
    const html = el.innerHTML;
    lastSyncedHtmlRef.current = html;
    const plain = extractPlainFromDom(el);
    props.onContentChange(plain, html);
  }

  function execFormat(command: string, value?: string) {
    const el = editorRef.current;
    if (!el) return;
    el.focus();
    try {
      document.execCommand(command, false, value);
    } catch {
      /* ignore */
    }
    emitCurrentContent();
  }

  function insertInlineCode() {
    const sel = window.getSelection();
    if (!sel || sel.isCollapsed) return;
    const text = sel.toString();
    insertRichSnippet(`<code>${escapeHtml(text)}</code>`);
  }

  function insertLink() {
    const sel = window.getSelection();
    if (!sel || sel.isCollapsed) return;
    const url = window.prompt('Enter link URL (https://...):', 'https://');
    if (!url || !url.trim()) return;
    execFormat('createLink', url.trim());
  }

  function insertRichSnippet(htmlSnippet: string) {
    const el = editorRef.current;
    if (!el) return;
    el.focus();
    try {
      document.execCommand('insertHTML', false, htmlSnippet);
    } catch {
      el.innerHTML += htmlSnippet;
    }
    emitCurrentContent();
  }

  function insertImageFile(file: File) {
    if (!file.type.startsWith('image/')) return;
    const reader = new FileReader();
    reader.onload = () => {
      const dataUrl = typeof reader.result === 'string' ? reader.result : '';
      if (!dataUrl) return;
      insertRichSnippet(
        `<figure class="desk-img-wrap" contenteditable="false"><img src="${dataUrl}" alt="${escapeHtml(file.name)}" style="width: 65%;" /></figure><p><br/></p>`
      );
    };
    reader.readAsDataURL(file);
  }

  function detectSlashTrigger() {
    const sel = window.getSelection();
    const el = editorRef.current;
    if (!sel || !sel.isCollapsed || !sel.anchorNode || !el || !el.contains(sel.anchorNode)) {
      setSlashMenu((s) => (s.open ? { ...s, open: false } : s));
      return;
    }
    const textNode = sel.anchorNode;
    if (textNode.nodeType !== Node.TEXT_NODE) {
      setSlashMenu((s) => (s.open ? { ...s, open: false } : s));
      return;
    }
    const beforeCaret = (textNode.textContent || '').slice(0, sel.anchorOffset);
    const match = beforeCaret.match(/(?:^|\s)\/([a-z0-9]*)$/i);
    if (!match) {
      setSlashMenu((s) => (s.open ? { ...s, open: false } : s));
      return;
    }
    const range = sel.getRangeAt(0).cloneRange();
    const rect = range.getBoundingClientRect();
    const menuMaxH = 280;
    const rawBottom = rect.bottom || 180;
    const top =
      rawBottom + menuMaxH + 16 > window.innerHeight
        ? Math.max(24, (rect.top || rawBottom) - menuMaxH - 8)
        : Math.max(40, rawBottom + 8);
    const left = Math.min(window.innerWidth - 280, Math.max(24, rect.left || 120));
    setSlashMenu({
      open: true,
      top,
      left,
      query: match[1] || '',
      selectedIdx: 0,
    });
  }

  function executeSlashCommand(cmd: SlashCommandItem) {
    const sel = window.getSelection();
    if (sel && sel.anchorNode && sel.anchorNode.nodeType === Node.TEXT_NODE) {
      const node = sel.anchorNode as Text;
      const before = (node.textContent || '').slice(0, sel.anchorOffset);
      const slashPos = before.lastIndexOf('/');
      if (slashPos >= 0) {
        const range = document.createRange();
        range.setStart(node, slashPos);
        range.setEnd(node, sel.anchorOffset);
        sel.removeAllRanges();
        sel.addRange(range);
        document.execCommand('delete', false);
      }
    }
    setSlashMenu((s) => ({ ...s, open: false, query: '' }));

    switch (cmd.id) {
      case 'h1':
        execFormat('formatBlock', 'H1');
        break;
      case 'h2':
        execFormat('formatBlock', 'H2');
        break;
      case 'h3':
        execFormat('formatBlock', 'H3');
        break;
      case 'bullet':
        execFormat('insertUnorderedList');
        break;
      case 'number':
        execFormat('insertOrderedList');
        break;
      case 'todo':
        insertRichSnippet(
          '<ul class="desk-checklist"><li><input type="checkbox" /> Task item</li></ul><p><br/></p>'
        );
        break;
      case 'quote':
        execFormat('formatBlock', 'BLOCKQUOTE');
        break;
      case 'divider':
        insertRichSnippet('<hr class="scene-break"/><p><br/></p>');
        break;
      case 'page':
        insertRichSnippet('<div class="page-break" data-page-break="true"></div><p><br/></p>');
        break;
      case 'table':
        insertRichSnippet(
          '<table class="desk-table"><thead><tr><th>Column 1</th><th>Column 2</th><th>Column 3</th></tr></thead><tbody><tr><td>Cell</td><td>Cell</td><td>Cell</td></tr></tbody></table><p><br/></p>'
        );
        break;
      case 'code':
        insertRichSnippet('<pre class="desk-code">Type preformatted text here...</pre><p><br/></p>');
        break;
      case 'image':
        imageInputRef.current?.click();
        break;
    }
  }

  function handleCanvasKeyDown(e: React.KeyboardEvent<HTMLDivElement>) {
    if (slashMenu.open) {
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        setSlashMenu((s) => ({
          ...s,
          selectedIdx:
            filteredSlashCommands.length === 0
              ? 0
              : (s.selectedIdx + 1) % filteredSlashCommands.length,
        }));
        return;
      }
      if (e.key === 'ArrowUp') {
        e.preventDefault();
        setSlashMenu((s) => ({
          ...s,
          selectedIdx:
            filteredSlashCommands.length === 0
              ? 0
              : (s.selectedIdx - 1 + filteredSlashCommands.length) % filteredSlashCommands.length,
        }));
        return;
      }
      if (e.key === 'Enter') {
        e.preventDefault();
        const chosen = filteredSlashCommands[slashMenu.selectedIdx] || filteredSlashCommands[0];
        if (chosen) executeSlashCommand(chosen);
        return;
      }
      if (e.key === 'Escape') {
        e.preventDefault();
        setSlashMenu((s) => ({ ...s, open: false }));
        return;
      }
    }
    if (e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) {
      markTypingQuiet();
    }
  }

  async function handleSmartPaste(e: React.ClipboardEvent<HTMLDivElement>) {
    // Support direct image paste from clipboard
    const files = Array.from(e.clipboardData.files || []);
    const pastedImg = files.find((f) => f.type.startsWith('image/'));
    if (pastedImg) {
      e.preventDefault();
      insertImageFile(pastedImg);
      return;
    }

    e.preventDefault();
    const el = editorRef.current;
    const beforeHtml = el ? el.innerHTML : '';
    const rawHtml = e.clipboardData.getData('text/html');
    const rawPlain = e.clipboardData.getData('text/plain');

    if (rawHtml && rawHtml.trim().length > 0) {
      try {
        const res = await fetch('/api/manuscript/clean-paste', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ html: rawHtml, plain: rawPlain }),
        });
        if (res.ok) {
          const data = await res.json();
          if (data.html) {
            insertRichSnippet(data.html);
            setPasteUndo({ beforeHtml, rawHtml });
            if (pasteTimerRef.current) window.clearTimeout(pasteTimerRef.current);
            pasteTimerRef.current = window.setTimeout(() => setPasteUndo(null), 9000);
            return;
          }
        }
      } catch {
        /* fall back cleanly to plain paste */
      }
    }

    if (rawPlain) {
      insertRichSnippet(plainToSimpleHtml(rawPlain));
    }
  }

  function handleRestoreRawPaste() {
    const el = editorRef.current;
    if (!el || !pasteUndo) return;
    // Strip only dangerous scripts before restoring user-requested original formatting
    const safeRaw = pasteUndo.rawHtml.replace(/<script[\s\S]*?<\/script>/gi, '');
    el.innerHTML = pasteUndo.beforeHtml;
    el.focus();
    try {
      document.execCommand('insertHTML', false, safeRaw);
    } catch {
      el.innerHTML += safeRaw;
    }
    emitCurrentContent();
    setPasteUndo(null);
  }

  function handleCanvasDrop(e: React.DragEvent<HTMLDivElement>) {
    const files = Array.from(e.dataTransfer.files || []).filter((f) => f.type.startsWith('image/'));
    if (files.length === 0) {
      setDragOver(false);
      return;
    }
    e.preventDefault();
    setDragOver(false);
    files.forEach(insertImageFile);
  }

  function handleCanvasClick(e: React.MouseEvent<HTMLDivElement>) {
    const target = e.target as HTMLElement;
    if (target.tagName === 'IMG') {
      const img = target as HTMLImageElement;
      setSelectedImg(img);
      setImgRect(img.getBoundingClientRect());
      setBubblePos((b) => (b.visible ? { ...b, visible: false } : b));
      return;
    }
    setSelectedImg(null);
    setImgRect(null);
    updateFocusActiveBlock();
  }

  function updateSelectionBubble() {
    updateFocusActiveBlock();
    const sel = window.getSelection();
    const el = editorRef.current;
    if (!sel || sel.rangeCount === 0 || !el || !el.contains(sel.anchorNode)) {
      props.onSelectionChange('');
      setBubblePos((b) => (b.visible ? { ...b, visible: false } : b));
      return;
    }
    const text = sel.toString();
    props.onSelectionChange(text);
    if (!text.trim() || sel.isCollapsed) {
      setBubblePos((b) => (b.visible ? { ...b, visible: false } : b));
      return;
    }
    const rect = sel.getRangeAt(0).getBoundingClientRect();
    if (rect.width === 0 && rect.height === 0) return;
    const left = Math.min(window.innerWidth - 220, Math.max(220, rect.left + rect.width / 2));
    const top = Math.max(52, rect.top - 10);
    setBubblePos({ top, left, visible: true });
  }

  function handleReplaceAll(replaceOneOnly: boolean) {
    if (!findQuery) {
      setFindStatus('Type a word or phrase to find first.');
      return;
    }
    const el = editorRef.current;
    if (!el) return;

    let count = 0;
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    const nodes: Text[] = [];
    let current = walker.nextNode();
    while (current) {
      nodes.push(current as Text);
      current = walker.nextNode();
    }

    for (const node of nodes) {
      const val = node.nodeValue || '';
      if (!val.includes(findQuery)) continue;
      if (replaceOneOnly) {
        node.nodeValue = val.replace(findQuery, replaceQuery);
        count = 1;
        break;
      } else {
        const parts = val.split(findQuery);
        count += parts.length - 1;
        node.nodeValue = parts.join(replaceQuery);
      }
    }

    if (count > 0) {
      emitCurrentContent();
      setFindStatus(`Replaced ${count} occurrence${count === 1 ? '' : 's'} of "${findQuery}".`);
    } else {
      setFindStatus(`No matches found for "${findQuery}".`);
    }
  }

  function startReadAloud() {
    if (!speechSupported) return;
    const el = editorRef.current;
    if (!el) return;

    if (isSpeaking && isPaused) {
      window.speechSynthesis.resume();
      setIsPaused(false);
      return;
    }

    window.speechSynthesis.cancel();
    speechAbortRef.current = false;

    const paraEls = Array.from(el.querySelectorAll('p, h1, h2, h3, blockquote, li'));
    const texts = paraEls.map((p) => (p.textContent || '').trim());
    if (texts.every((t) => t.length === 0)) return;

    const voice = voices.find((v) => v.voiceURI === selectedVoiceUri) || null;
    setIsSpeaking(true);
    setIsPaused(false);

    const speakIndex = (idx: number) => {
      if (speechAbortRef.current || idx >= texts.length) {
        setIsSpeaking(false);
        setIsPaused(false);
        setActiveParaIndex(-1);
        return;
      }
      if (!texts[idx]) {
        speakIndex(idx + 1);
        return;
      }
      setActiveParaIndex(idx);
      const utter = new SpeechSynthesisUtterance(texts[idx]);
      utter.rate = speechRate;
      if (voice) utter.voice = voice;
      utter.onend = () => speakIndex(idx + 1);
      utter.onerror = () => {
        setIsSpeaking(false);
        setIsPaused(false);
        setActiveParaIndex(-1);
      };
      window.speechSynthesis.speak(utter);
    };

    speakIndex(0);
  }

  function pauseReadAloud() {
    if (!speechSupported || !isSpeaking) return;
    window.speechSynthesis.pause();
    setIsPaused(true);
  }

  function stopReadAloud() {
    if (!speechSupported) return;
    speechAbortRef.current = true;
    window.speechSynthesis.cancel();
    setIsSpeaking(false);
    setIsPaused(false);
    setActiveParaIndex(-1);
  }

  const fontCss =
    fontFamily === 'sans'
      ? "'Segoe UI', system-ui, sans-serif"
      : fontFamily === 'serif'
        ? "'Times New Roman', Garamond, Georgia, serif"
        : "Georgia, 'Cambria', serif";

  const pendingOps = (props.chapterReview?.patchOps || []).filter((o) => o.status === 'pending');

  return (
    <div className={`rich-desk-wrap ${focusMode ? 'focus-zen' : ''}`}>
      {/* Hidden local image picker for /image slash command */}
      <input
        ref={imageInputRef}
        type="file"
        accept="image/*"
        style={{ display: 'none' }}
        onChange={(e) => {
          const f = e.target.files?.[0];
          if (f) insertImageFile(f);
          e.target.value = '';
        }}
      />

      {/* Minimal Collapsible Top Bar (Auto-dims quietly while typing) */}
      <div
        className={`rich-minibar ${typingQuiet ? 'typing-quiet' : ''}`}
        onMouseEnter={() => setTypingQuiet(false)}
      >
        <div className="rich-minibar-left">
          <div className="rich-menu-anchor">
            <button
              type="button"
              className="rich-tb-btn"
              onClick={() => setShowFileMenu((v) => !v)}
            >
              File &amp; Export ▾
            </button>
            {showFileMenu && (
              <div className="rich-dropdown" role="menu">
                <button
                  type="button"
                  className="rich-dropdown-item"
                  disabled={props.busy}
                  onClick={() => {
                    setShowFileMenu(false);
                    void props.onSaveManuscript();
                  }}
                >
                  <span>Save Manuscript</span>
                  <span className="rich-slash-hint">.docx</span>
                </button>
                <div className="rich-dropdown-sep" />
                <button
                  type="button"
                  className="rich-dropdown-item"
                  disabled={props.busy || !props.plainText.trim()}
                  onClick={() => {
                    setShowFileMenu(false);
                    void props.onExportPdf();
                  }}
                >
                  <span>Export Print-Ready PDF</span>
                  <span className="rich-slash-hint">.pdf</span>
                </button>
                <button
                  type="button"
                  className="rich-dropdown-item"
                  disabled={props.busy || !props.plainText.trim()}
                  onClick={() => {
                    setShowFileMenu(false);
                    void props.onExportEpub();
                  }}
                >
                  <span>Export KDP EPUB 3</span>
                  <span className="rich-slash-hint">.epub</span>
                </button>
                <button
                  type="button"
                  className="rich-dropdown-item"
                  disabled={props.busy || !props.plainText.trim()}
                  onClick={() => {
                    setShowFileMenu(false);
                    void props.onExportRtf();
                  }}
                >
                  <span>Export Rich Text</span>
                  <span className="rich-slash-hint">.rtf</span>
                </button>
                <button
                  type="button"
                  className="rich-dropdown-item"
                  disabled={props.busy || !props.plainText.trim()}
                  onClick={() => {
                    setShowFileMenu(false);
                    void props.onExportHtml();
                  }}
                >
                  <span>Export Standalone Web Page</span>
                  <span className="rich-slash-hint">.html</span>
                </button>
                <button
                  type="button"
                  className="rich-dropdown-item"
                  disabled={props.busy || !props.plainText.trim()}
                  onClick={() => {
                    setShowFileMenu(false);
                    void props.onExportMarkdown();
                  }}
                >
                  <span>Export Markdown</span>
                  <span className="rich-slash-hint">.md</span>
                </button>
              </div>
            )}
          </div>

          <button
            type="button"
            className="rich-tb-btn"
            title="Undo (Ctrl+Z)"
            onClick={() => execFormat('undo')}
          >
            Undo
          </button>
          <button
            type="button"
            className="rich-tb-btn"
            title="Redo (Ctrl+Y)"
            onClick={() => execFormat('redo')}
          >
            Redo
          </button>
          <button
            type="button"
            className={`rich-tb-btn ${showTimeMachine ? 'active' : ''}`}
            onClick={() => setShowTimeMachine((v) => !v)}
          >
            History ({props.snapshots.length})
          </button>
        </div>

        <div className="rich-minibar-right">
          <button
            type="button"
            className="btn-primary"
            style={{ padding: '5px 11px', fontSize: 12 }}
            disabled={props.busy || !props.plainText.trim()}
            onClick={() =>
              void props.onReviewChapter(props.craftPreferences.preferredAiProvider || 'auto', false)
            }
          >
            Check Chapter
          </button>
          <button
            type="button"
            className={`rich-tb-btn ${showStudioTools ? 'active' : ''}`}
            onClick={() => setShowStudioTools((v) => !v)}
          >
            {showStudioTools ? 'Hide Tools ▴' : 'Tools ▾'}
          </button>
          <button
            type="button"
            className={`rich-tb-btn ${focusMode ? 'active' : ''}`}
            onClick={() => setFocusMode((v) => !v)}
          >
            {focusMode ? 'Exit Focus (Esc)' : 'Focus Mode'}
          </button>
          <button
            type="button"
            className="rich-tb-btn"
            title="Switch Dark / Paper Light Canvas"
            onClick={props.onToggleLightTheme}
          >
            {props.isLightTheme ? 'Dark' : 'Light'}
          </button>
        </div>
      </div>

      {/* Collapsible On-Demand Studio Tools (Hidden by default so the canvas stays clutter-free) */}
      {showStudioTools && (
        <>
          <div className="rich-toolbar" role="toolbar" aria-label="Optional Formatting Controls">
            <select
              aria-label="Font Family"
              className="rich-tb-select"
              value={fontFamily}
              onChange={(e) => setFontFamily(e.target.value as 'serif' | 'sans' | 'classic')}
            >
              <option value="classic">Classic Book (Georgia)</option>
              <option value="serif">Literary Serif</option>
              <option value="sans">Clean Sans (Segoe UI)</option>
            </select>

            <div className="rich-tb-group">
              <button
                type="button"
                className="rich-tb-btn"
                onClick={() => setFontSizePx((s) => Math.max(13, s - 1))}
              >
                A−
              </button>
              <span className="rich-tb-size">{fontSizePx}px</span>
              <button
                type="button"
                className="rich-tb-btn"
                onClick={() => setFontSizePx((s) => Math.min(24, s + 1))}
              >
                A+
              </button>
            </div>

            <div className="rich-tb-group">
              <button type="button" className="rich-tb-btn" onClick={() => execFormat('justifyLeft')}>
                Left
              </button>
              <button type="button" className="rich-tb-btn" onClick={() => execFormat('justifyCenter')}>
                Center
              </button>
              <button type="button" className="rich-tb-btn" onClick={() => execFormat('justifyRight')}>
                Right
              </button>
              <button type="button" className="rich-tb-btn" onClick={() => execFormat('justifyFull')}>
                Justify
              </button>
            </div>

            <div className="rich-tb-group">
              <button
                type="button"
                className={`rich-tb-btn ${showFindReplace ? 'active' : ''}`}
                onClick={() => setShowFindReplace((v) => !v)}
              >
                Find &amp; Replace
              </button>
              <button
                type="button"
                className="rich-tb-btn"
                onClick={() => imageInputRef.current?.click()}
              >
                + Image
              </button>
              <select
                aria-label="EPUB Typography Theme"
                className="rich-tb-select"
                value={props.epubTheme}
                onChange={(e) =>
                  props.onChangeEpubTheme(e.target.value as 'classic' | 'modern' | 'cozy')
                }
              >
                <option value="classic">EPUB: Classic Novel</option>
                <option value="modern">EPUB: Modern Clean</option>
                <option value="cozy">EPUB: Cozy Serif</option>
              </select>
            </div>

            <div className="rich-tb-group">
              <select
                aria-label="AI Browser Partner"
                className="rich-tb-select"
                value={props.craftPreferences.preferredAiProvider || 'auto'}
                onChange={(e) =>
                  props.onUpdateCraftPreferences({
                    ...props.craftPreferences,
                    preferredAiProvider: e.target.value,
                  })
                }
              >
                <option value="auto">AI Partner: Auto (Open Tab)</option>
                <option value="gemini">AI Partner: Gemini</option>
                <option value="chatgpt">AI Partner: ChatGPT</option>
                <option value="claude">AI Partner: Claude</option>
              </select>
              {props.chapterReview && (
                <button
                  type="button"
                  className="rich-tb-btn"
                  disabled={props.busy || !props.plainText.trim()}
                  onClick={() =>
                    void props.onReviewChapter(
                      props.craftPreferences.preferredAiProvider || 'auto',
                      true
                    )
                  }
                >
                  Re-Check Fresh
                </button>
              )}
            </div>
          </div>

          <div className="rich-subbar">
            {speechSupported && (
              <div className="rich-tb-group">
                {!isSpeaking || isPaused ? (
                  <button type="button" className="rich-tb-btn" onClick={startReadAloud}>
                    {isPaused ? 'Resume Reading' : 'Read Chapter Aloud'}
                  </button>
                ) : (
                  <button type="button" className="rich-tb-btn" onClick={pauseReadAloud}>
                    Pause Reading
                  </button>
                )}
                {isSpeaking && (
                  <button type="button" className="rich-tb-btn" onClick={stopReadAloud}>
                    Stop
                  </button>
                )}
                <label
                  style={{
                    display: 'inline-flex',
                    alignItems: 'center',
                    gap: 6,
                    fontSize: 12,
                    color: 'var(--text-secondary)',
                  }}
                >
                  {speechRate.toFixed(2)}×
                  <input
                    type="range"
                    min={0.75}
                    max={1.5}
                    step={0.05}
                    value={speechRate}
                    onChange={(e) => setSpeechRate(Number(e.target.value))}
                    style={{ width: 68 }}
                  />
                </label>
                {voices.length > 1 && (
                  <select
                    aria-label="Read Aloud Voice"
                    className="rich-tb-select"
                    value={selectedVoiceUri}
                    onChange={(e) => setSelectedVoiceUri(e.target.value)}
                    style={{ maxWidth: 160 }}
                  >
                    {voices.slice(0, 10).map((v) => (
                      <option key={v.voiceURI} value={v.voiceURI}>
                        {v.name.replace(/^Microsoft\s+/i, '')}
                      </option>
                    ))}
                  </select>
                )}
              </div>
            )}

            <div className="rich-tb-group" style={{ marginLeft: 'auto' }}>
              <button
                type="button"
                className={`rich-tb-btn ${showPreFlight ? 'active' : ''}`}
                onClick={() => setShowPreFlight((v) => !v)}
              >
                Offline Audit ({props.preFlight?.totalIssues ?? 0})
              </button>
              <button
                type="button"
                className={`rich-tb-btn ${showStyleRules ? 'active' : ''}`}
                onClick={() => setShowStyleRules((v) => !v)}
              >
                Style Rules ({props.craftPreferences.spellingVariant || 'UK'})
              </button>
            </div>
          </div>
        </>
      )}

      {/* Find & Replace Drawer */}
      {showFindReplace && (
        <div className="rich-subbar">
          <input
            type="text"
            placeholder="Find text..."
            value={findQuery}
            onChange={(e) => setFindQuery(e.target.value)}
            style={{ maxWidth: 200 }}
          />
          <input
            type="text"
            placeholder="Replace with..."
            value={replaceQuery}
            onChange={(e) => setReplaceQuery(e.target.value)}
            style={{ maxWidth: 200 }}
          />
          <button type="button" className="btn-secondary" onClick={() => handleReplaceAll(true)}>
            Replace Next
          </button>
          <button type="button" className="btn-secondary" onClick={() => handleReplaceAll(false)}>
            Replace All
          </button>
          {findStatus && <span className="pill">{findStatus}</span>}
        </div>
      )}

      {/* Smart Paste Undo Toast */}
      {pasteUndo && (
        <div className="rich-paste-toast" role="status">
          <span>Smart Paste cleaned messy external formatting automatically.</span>
          <div style={{ display: 'flex', gap: 6 }}>
            <button type="button" className="rich-tb-btn" onClick={handleRestoreRawPaste}>
              Keep Original Formatting
            </button>
            <button type="button" className="rich-tb-btn" onClick={() => setPasteUndo(null)}>
              Dismiss
            </button>
          </div>
        </div>
      )}

      {/* Author Craft Preferences Drawer */}
      {showStyleRules && (
        <div className="rich-drawer">
          <div className="hero-top">
            <div>
              <strong style={{ fontSize: 14 }}>Author Style Rules (Remembered for Every Review)</strong>
              <p className="editorial-card-sub" style={{ margin: '4px 0 0' }}>
                Set your spelling standard and intentional dialect or names so the editorial checker respects your voice.
              </p>
            </div>
          </div>
          <div className="grid-form" style={{ marginTop: 10 }}>
            <div className="field">
              <label htmlFor="craft-spelling">Spelling Standard</label>
              <select
                id="craft-spelling"
                value={props.craftPreferences.spellingVariant || 'UK'}
                onChange={(e) =>
                  props.onUpdateCraftPreferences({
                    ...props.craftPreferences,
                    spellingVariant: e.target.value,
                  })
                }
              >
                <option value="UK">British English (colour, organise, travelled)</option>
                <option value="US">American English (color, organize, traveled)</option>
              </select>
            </div>
            <div className="field">
              <label htmlFor="craft-words">Intentional Words / Dialect / Names (comma-separated)</label>
              <input
                id="craft-words"
                placeholder="e.g. bairn, aye, Moorgate, Sara"
                value={intentionalInput}
                onChange={(e) => setIntentionalInput(e.target.value)}
                onBlur={() =>
                  props.onUpdateCraftPreferences({
                    ...props.craftPreferences,
                    intentionalWords: intentionalInput
                      .split(',')
                      .map((w) => w.trim())
                      .filter(Boolean),
                  })
                }
              />
            </div>
            <div className="field full">
              <label htmlFor="craft-notes">Personal Voice &amp; Genre Notes</label>
              <input
                id="craft-notes"
                placeholder="e.g. Keep cosy British village tone; never modernise period dialogue."
                value={props.craftPreferences.styleNotes || ''}
                onChange={(e) =>
                  props.onUpdateCraftPreferences({
                    ...props.craftPreferences,
                    styleNotes: e.target.value,
                  })
                }
              />
            </div>
          </div>
        </div>
      )}

      {/* Offline Deterministic Pre-Flight Audit + Living Cast Sheet */}
      {showPreFlight && props.preFlight && (
        <div className="rich-drawer">
          <div className="hero-top">
            <div>
              <strong style={{ fontSize: 14 }}>
                Offline Pre-Flight Manuscript Audit &amp; Living Cast Sheet (Zero AI Turns)
              </strong>
              <p className="editorial-card-sub" style={{ margin: '4px 0 0' }}>
                Checks chapter-boundary overlaps, repeated opening stems, orphaned dialogue, stray notes, and character spelling consistency.
              </p>
            </div>
            <div className="pill-row">
              <span className={`pill ${props.preFlight.overlapCount > 0 ? 'amber' : 'ok'}`}>
                Overlaps: {props.preFlight.overlapCount}
              </span>
              <span className={`pill ${props.preFlight.openingStemCount > 0 ? 'amber' : 'ok'}`}>
                Opening Stems: {props.preFlight.openingStemCount}
              </span>
              <span className={`pill ${props.preFlight.orphanOrStrayCount > 0 ? 'amber' : 'ok'}`}>
                Orphans/Notes: {props.preFlight.orphanOrStrayCount}
              </span>
              <span className={`pill ${props.preFlight.castConsistencyCount > 0 ? 'amber' : 'ok'}`}>
                Cast Alerts: {props.preFlight.castConsistencyCount}
              </span>
            </div>
          </div>

          {props.preFlight.issues.length === 0 ? (
            <div className="notice" style={{ marginTop: 10 }}>
              Clean offline pre-flight pass — no chapter overlaps, stray draft notes, or character spelling drift detected.
            </div>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 6, marginTop: 10 }}>
              {props.preFlight.issues.map((issue, i) => (
                <div key={i} className="preflight-row">
                  <span className={`pill ${issue.severity === 'warn' ? 'amber' : 'violet'}`}>
                    {issue.category.toUpperCase()}
                  </span>
                  <strong>{issue.location}:</strong>
                  <span>{issue.detail}</span>
                </div>
              ))}
            </div>
          )}

          {props.preFlight.livingCast.length > 0 && (
            <div style={{ marginTop: 12 }}>
              <div className="pane-label" style={{ marginBottom: 6 }}>
                Living Cast &amp; Chapter Appearances ({props.preFlight.livingCast.length})
              </div>
              <div className="pill-row">
                {props.preFlight.livingCast.slice(0, 16).map((c) => (
                  <span
                    key={c.name}
                    className={`pill ${c.possibleDuplicateOf ? 'amber' : ''}`}
                    title={c.firstContext}
                  >
                    {c.name} ({c.totalMentions}× · Ch {c.chapters.slice(0, 5).join(',')}
                    {c.chapters.length > 5 ? '…' : ''})
                    {c.possibleDuplicateOf ? ` ⚠ like ${c.possibleDuplicateOf}?` : ''}
                  </span>
                ))}
              </div>
            </div>
          )}
        </div>
      )}

      {/* Time Machine Revision Snapshots Drawer */}
      {showTimeMachine && (
        <div className="rich-drawer">
          <div className="hero-top">
            <div>
              <strong style={{ fontSize: 14 }}>Local Revision History (Time Machine)</strong>
              <p className="editorial-card-sub" style={{ margin: '4px 0 0' }}>
                Automatic timestamped snapshots every 2 minutes + before every applied suggestion. Restore any earlier version in one click.
              </p>
            </div>
            <button
              type="button"
              className="btn-secondary"
              disabled={props.busy || !props.plainText.trim()}
              onClick={() => void props.onCreateSnapshot(`Manual checkpoint — ${props.chapterHeading}`)}
            >
              + Save Snapshot Now
            </button>
          </div>
          {props.snapshots.length === 0 ? (
            <p className="editorial-card-sub" style={{ marginTop: 10, marginBottom: 0 }}>
              No snapshots archived yet. Snapshots save automatically as you write or whenever you apply a suggestion.
            </p>
          ) : (
            <div
              style={{
                display: 'flex',
                flexDirection: 'column',
                gap: 6,
                marginTop: 10,
                maxHeight: 220,
                overflowY: 'auto',
              }}
            >
              {props.snapshots.slice(0, 20).map((snap) => (
                <div
                  key={snap.snapshotId}
                  className="preflight-row"
                  style={{ justifyContent: 'space-between' }}
                >
                  <div>
                    <strong>{snap.chapterHeading}</strong> · {snap.note}{' '}
                    <span style={{ color: 'var(--text-secondary)', fontSize: 12 }}>
                      ({snap.wordCount.toLocaleString()}w ·{' '}
                      {new Date(snap.createdAtUtc).toLocaleString()})
                    </span>
                  </div>
                  <button
                    type="button"
                    className="btn-secondary"
                    disabled={props.busy}
                    onClick={() => void props.onRestoreSnapshot(snap.snapshotId)}
                  >
                    Restore Earlier Version
                  </button>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {/* Structured PATCH_OPS One-Click Editorial Suggestion Cards */}
      {props.chapterReview && (
        <div className="rich-drawer">
          <div className="hero-top">
            <div>
              <strong style={{ fontSize: 14 }}>
                Editorial Suggestion Cards — {props.chapterHeading}
              </strong>
              <p className="editorial-card-sub" style={{ margin: '4px 0 0' }}>
                {props.chapterReview.message}
              </p>
            </div>
            <div className="pill-row">
              <span
                className={`pill ${props.chapterReview.verdict === 'APPROVED' ? 'ok' : 'violet'}`}
              >
                {props.chapterReview.verdict}
              </span>
              {props.chapterReview.fromCache && (
                <span className="pill ok">SHA-256 CACHED · 0 TURNS</span>
              )}
            </div>
          </div>

          {pendingOps.length > 0 && (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 10, marginTop: 12 }}>
              {pendingOps.map((op) => (
                <div key={op.id} className="patch-card">
                  <div className="patch-card-head">
                    <div className="pill-row">
                      <span className="pill amber">{op.op}</span>
                      <span className="pill violet">{op.reason}</span>
                    </div>
                    <div className="hero-actions">
                      <button
                        type="button"
                        className="btn-primary"
                        disabled={props.busy}
                        onClick={() => void props.onApplyPatchOp(op)}
                      >
                        Apply Suggestion
                      </button>
                      <button
                        type="button"
                        className="btn-secondary"
                        disabled={props.busy}
                        onClick={() => void props.onDismissPatchOp(op)}
                      >
                        Keep My Wording
                      </button>
                    </div>
                  </div>
                  <div className="patch-diff-grid">
                    <div className="patch-col before">
                      <span className="pane-label">Current Line in Your Chapter</span>
                      <p>“{op.anchor}”</p>
                    </div>
                    <div className="patch-col after">
                      <span className="pane-label">
                        {op.op === 'DELETE' ? 'Suggested Action' : 'Suggested Wording'}
                      </span>
                      <p>
                        {op.op === 'DELETE'
                          ? '(Remove this phrase cleanly)'
                          : `“${op.suggestion}”`}
                      </p>
                    </div>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {/* Contextual Floating Bubble Toolbar (Renders ONLY when text is selected) */}
      {bubblePos.visible && (
        <div
          className="rich-float-bubble"
          style={{ top: bubblePos.top, left: bubblePos.left }}
          role="toolbar"
          aria-label="Selection Formatting"
          onMouseDown={(e) => e.preventDefault()}
        >
          <button type="button" className="rich-tb-btn" title="Bold" onClick={() => execFormat('bold')}>
            <strong>B</strong>
          </button>
          <button type="button" className="rich-tb-btn" title="Italic" onClick={() => execFormat('italic')}>
            <em>I</em>
          </button>
          <button type="button" className="rich-tb-btn" title="Underline" onClick={() => execFormat('underline')}>
            <u>U</u>
          </button>
          <button type="button" className="rich-tb-btn" title="Strikethrough" onClick={() => execFormat('strikeThrough')}>
            <s>S</s>
          </button>
          <button type="button" className="rich-tb-btn" title="Inline Code" onClick={insertInlineCode}>
            {'</>'}
          </button>
          <button type="button" className="rich-tb-btn" title="Insert Link" onClick={insertLink}>
            Link
          </button>
          <span className="rich-float-sep" />
          <button type="button" className="rich-tb-btn" title="Heading 1" onClick={() => execFormat('formatBlock', 'H1')}>
            H1
          </button>
          <button type="button" className="rich-tb-btn" title="Heading 2" onClick={() => execFormat('formatBlock', 'H2')}>
            H2
          </button>
          <button type="button" className="rich-tb-btn" title="Blockquote" onClick={() => execFormat('formatBlock', 'BLOCKQUOTE')}>
            “”
          </button>
          {props.onInlineAssist && (
            <>
              <span className="rich-float-sep" />
              <button
                type="button"
                className="rich-tb-btn active"
                title="Ask AI partner for rewrite suggestions on highlighted passage"
                onClick={() => {
                  setBubblePos((b) => ({ ...b, visible: false }));
                  props.onInlineAssist?.('rewrite');
                }}
              >
                Ask AI
              </button>
            </>
          )}
        </div>
      )}

      {/* Inline / Slash Command Palette */}
      {slashMenu.open && filteredSlashCommands.length > 0 && (
        <div
          className="rich-slash-menu"
          style={{ top: slashMenu.top, left: slashMenu.left }}
          role="listbox"
          aria-label="Insert Block Commands"
          onMouseDown={(e) => e.preventDefault()}
        >
          <div className="rich-slash-head">Insert Block (↑↓ + Enter)</div>
          {filteredSlashCommands.map((cmd, idx) => (
            <button
              key={cmd.id}
              type="button"
              role="option"
              aria-selected={idx === slashMenu.selectedIdx}
              className={`rich-slash-item ${idx === slashMenu.selectedIdx ? 'selected' : ''}`}
              onClick={() => executeSlashCommand(cmd)}
            >
              <span>{cmd.label}</span>
              <span className="rich-slash-hint">{cmd.command}</span>
            </button>
          ))}
        </div>
      )}

      {/* Resizable Image Overlay & Corner Drag Handle */}
      {selectedImg && imgRect && (
        <div
          className="desk-img-overlay"
          style={{
            top: imgRect.top,
            left: imgRect.left,
            width: imgRect.width,
            height: imgRect.height,
          }}
        >
          <div className="desk-img-controls">
            {(['40%', '65%', '100%'] as const).map((pct) => (
              <button
                key={pct}
                type="button"
                className="rich-tb-btn"
                onClick={() => {
                  selectedImg.style.width = pct;
                  setImgRect(selectedImg.getBoundingClientRect());
                  emitCurrentContent();
                }}
              >
                {pct}
              </button>
            ))}
            <button
              type="button"
              className="rich-tb-btn"
              onClick={() => {
                const fig = selectedImg.closest('figure');
                if (fig) fig.remove();
                else selectedImg.remove();
                setSelectedImg(null);
                setImgRect(null);
                emitCurrentContent();
              }}
            >
              Remove
            </button>
          </div>
          <div
            className="desk-img-handle"
            title="Drag corner to resize image"
            onMouseDown={(e) => {
              e.preventDefault();
              e.stopPropagation();
              resizeDragRef.current = {
                startX: e.clientX,
                startWidth: selectedImg.getBoundingClientRect().width,
                img: selectedImg,
              };
            }}
          />
        </div>
      )}

      {/* Clean, Distraction-Free Writing Canvas */}
      <div
        ref={editorRef}
        className={`rich-editor-canvas ${focusMode ? 'focus-mode' : ''} ${dragOver ? 'drag-over' : ''}`}
        contentEditable
        suppressContentEditableWarning
        spellCheck={spellCheckOn}
        style={{ fontFamily: fontCss, fontSize: `${fontSizePx}px` }}
        onInput={() => {
          emitCurrentContent();
          detectSlashTrigger();
          updateFocusActiveBlock();
        }}
        onKeyDown={handleCanvasKeyDown}
        onPaste={(e) => void handleSmartPaste(e)}
        onDragOver={(e) => {
          if (Array.from(e.dataTransfer.types || []).includes('Files')) {
            e.preventDefault();
            setDragOver(true);
          }
        }}
        onDragLeave={() => setDragOver(false)}
        onDrop={handleCanvasDrop}
        onClick={handleCanvasClick}
        onMouseUp={updateSelectionBubble}
        onKeyUp={updateSelectionBubble}
        aria-label="Manuscript Writing Canvas"
      />

      {/* Quiet, Informative Writing Comfort Status Footer */}
      <div className="rich-statusbar">
        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 10 }}>
          <span>
            <strong>{props.wordCount.toLocaleString()}</strong> words ·{' '}
            {charCount.toLocaleString()} chars · ~{readingMinutes} min read · ~{estimatedPages} paperback pages
          </span>
          <button
            type="button"
            className="rich-tb-btn"
            style={{ minHeight: 22, padding: '1px 7px' }}
            onClick={() => setSpellCheckOn((v) => !v)}
          >
            Spellcheck: {spellCheckOn ? 'ON' : 'OFF'}
          </button>
        </div>

        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 10 }}>
          <span>Type <strong>/</strong> for blocks · Select text to format · Drop images</span>
          <span className={`pill ${props.autoSaveState === 'saving' ? 'amber' : 'ok'}`}>
            {props.autoSaveState === 'saving' ? 'Auto-saving...' : 'Saved'}
          </span>
        </div>
      </div>
    </div>
  );
}
