// AQueen dashboard (AB#814). Plain ES module, no build step, no framework.
// Every piece of server-supplied text reaches the page through textContent / DOM
// APIs only — never parsed as markup (WebUiSmokeTests guards the HTML sinks).
//
// Vocabulary on screen: Tasks (runs), Checks (success criteria), Projects, Agents.

const LIST_POLL_MS = 3000;
const PROJECTS_POLL_MS = 10000;
const MODEL_POLL_MS = 60000;
const NOW_COST_POLL_MS = 6000;
const DETAIL_POLL_MS = 2000;
const LATE_ARTIFACT_ATTEMPTS = 5;
const FINAL_AFTER_MS = 30000;
const SIDE_REQUEST_CONCURRENCY = 3;
const RECENT_PAGE = 30;
const NOW_FINISHED_MAX = 6;
const RECENT_DIRS_KEY = 'aqueen.recentDirs';
const RECENT_DIRS_MAX = 10;
const DIFF_LCS_MAX_LINES = 2000;
const DIFF_CONTEXT = 3;
const OUTPUT_MAX_CHARS = 20000;
const OTHER_FOLDER = '__folder';
const TASK_ID = /^[0-9A-HJKMNP-TV-Z]{26}$/;
const ACTIVE = new Set(['pending', 'running']);
const TERMINAL_PHASES = new Set(['finished', 'stopped', 'failed']);
const BASE_TITLE = 'AQueen';

// Four owner-facing phases over the engine's stages (RunPhase, snake_case).
const PHASES = [
  { key: 'plan', label: 'Plan' },
  { key: 'build', label: 'Build' },
  { key: 'verify', label: 'Verify' },
  { key: 'judge', label: 'Judge' },
];
const BASELINE_PHASES = PHASES.filter((p) => p.key !== 'judge');

const STAGES = {
  planning: { phase: 'plan', doing: 'Planning' },
  recall: { phase: 'plan', doing: 'Recalling similar tasks' },
  acting: { phase: 'build', actor: 'ant', verb: 'editing' },
  reference_tests: { phase: 'verify', doing: 'Running reference tests' },
  domain_checks: { phase: 'verify', doing: 'Running domain checks' },
  diff: { phase: 'verify', doing: 'Collecting changes' },
  critic: { phase: 'judge', actor: 'critic', verb: 'reviewing' },
  grading: { phase: 'judge', actor: 'semantic-grader', verb: 'scoring' },
  healing: { phase: 'judge', doing: 'Healing' },
  memory: { phase: 'judge', doing: 'Saving to memory' },
};

const ACTORS = {
  'ide-ant': { name: 'Ant', role: 'Edits files and runs tools', phase: 'build' },
  'baseline-ant': { name: 'Baseline ant', role: 'Works without review', phase: 'build' },
  gate1: { name: 'Inline critic', role: 'Checks risky steps before they run', phase: 'build' },
  critic: { name: 'Critic', role: 'Judges the result', phase: 'judge' },
  'semantic-grader': { name: 'Grader', role: 'Scores the quality of the change', phase: 'judge' },
};

const PROVIDERS = {
  anthropic: 'Anthropic API',
  'claude-cli': 'Claude CLI',
  claude_cli: 'Claude CLI',
  ollama: 'Ollama',
  llamacpp: 'llama.cpp',
  'llama-cpp': 'llama.cpp',
  llama_cpp: 'llama.cpp',
};
const CLOUD_PROVIDERS = new Set(['anthropic', 'claude-cli', 'claude_cli']);

const ACTION_LABELS = {
  read_file: 'Read',
  edit_file: 'Edited',
  replace_in_file: 'Edited',
  list_files: 'Listed',
  run_tests: 'Ran tests',
  ask_owner: 'Asked you',
};

const ACTION_LABELS_NO_TARGET = {
  list_files: 'Listed files',
  read_file: 'Read a file',
};

const CHECK_KINDS = {
  exitCode: 'Command exit code',
  fileUnchanged: 'File left unchanged',
  referenceTests: 'Reference tests',
  domainCheck: 'Domain check',
};

const VERDICTS = {
  accepted: { label: 'Accepted', tone: 'ok' },
  rejected: { label: 'Rejected', tone: 'bad' },
  review_queue: { label: 'Needs review', tone: 'warn' },
};

const $ = (id) => document.getElementById(id);
const narrowLayout = window.matchMedia('(max-width: 899px)');

// ---------- DOM + formatting helpers ----------

function el(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined && text !== null && text !== '') node.textContent = String(text);
  if (className) node.className = className;
  return node;
}

function setText(node, text) {
  const value = text === undefined || text === null ? '' : String(text);
  if (node.textContent !== value) node.textContent = value;
}

function setHidden(node, hidden) {
  if (node.hidden !== Boolean(hidden)) node.hidden = Boolean(hidden);
}

function setAttr(node, name, value) {
  if (value === null || value === undefined || value === false) {
    if (node.hasAttribute(name)) node.removeAttribute(name);
  } else if (node.getAttribute(name) !== String(value)) {
    node.setAttribute(name, String(value));
  }
}

function setClass(node, className) {
  if (node.className !== className) node.className = className;
}

// Errors are announced (role=alert) — so the text is written only when it changes.
function showError(node, message) {
  if (!node.hasAttribute('role')) node.setAttribute('role', 'alert');
  setText(node, message || '');
  setHidden(node, !message);
}

function srOnly(text) {
  return el('span', text, 'sr-only');
}

const SVG_NS = 'http://www.w3.org/2000/svg';
const ICONS = {
  check: [['path', { d: 'M5 12.5l4.5 4.5L19 7.5' }]],
  x: [['path', { d: 'M7 7l10 10M17 7L7 17' }]],
  stop: [['rect', { x: '7', y: '7', width: '10', height: '10', rx: '1.5', class: 'icon-fill' }]],
  clock: [['circle', { cx: '12', cy: '12', r: '8' }], ['path', { d: 'M12 8v4l2.5 2' }]],
  question: [['circle', { cx: '12', cy: '12', r: '8.5' }], ['path', { d: 'M9.8 9.6a2.3 2.3 0 1 1 3.2 2.1c-.6.3-1 .8-1 1.5v.4M12 16.6v.1' }]],
  live: [['circle', { cx: '12', cy: '12', r: '4.5', class: 'icon-fill' }]],
  pending: [['circle', { cx: '12', cy: '12', r: '7' }]],
  skip: [['path', { d: 'M7 12h10' }]],
  flag: [['path', { d: 'M7 20V5m0 0h9l-1.8 3.5L16 12H7' }]],
};

function icon(name, className) {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('focusable', 'false');
  svg.setAttribute('class', `icon icon-${name}${className ? ` ${className}` : ''}`);
  (ICONS[name] || []).forEach(([tag, attrs]) => {
    const shape = document.createElementNS(SVG_NS, tag);
    Object.entries(attrs).forEach(([k, v]) => shape.setAttribute(k, v));
    svg.append(shape);
  });
  return svg;
}

function setIcon(holder, name) {
  if (holder.dataset.icon === name) return;
  holder.dataset.icon = name;
  holder.replaceChildren(icon(name));
}

function humanize(value) {
  if (value === undefined || value === null || value === '') return '';
  const text = String(value).replace(/_/g, ' ');
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function toMs(value) {
  if (!value) return NaN;
  return new Date(value).getTime();
}

function formatTime(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return value ? String(value) : '';
  return new Date(ms).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'medium' });
}

function formatShortTime(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return '';
  const date = new Date(ms);
  return date.toDateString() === new Date().toDateString()
    ? date.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' })
    : date.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
}

function formatDuration(ms) {
  if (!Number.isFinite(ms) || ms < 0) return '';
  if (ms < 1000) return `${Math.round(ms)} ms`;
  const totalSeconds = Math.round(ms / 1000);
  if (totalSeconds < 60) return `${totalSeconds}s`;
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const seconds = totalSeconds % 60;
  if (hours > 0) return `${hours}h ${String(minutes).padStart(2, '0')}m`;
  return `${minutes}m ${String(seconds).padStart(2, '0')}s`;
}

// Budget-style duration: "15m", "1h 30m" — no seconds noise.
function formatLimit(ms) {
  if (!Number.isFinite(ms) || ms <= 0) return '';
  const minutes = Math.round(ms / 60000);
  if (minutes < 1) return formatDuration(ms);
  if (minutes < 60) return `${minutes}m`;
  const h = Math.floor(minutes / 60);
  const m = minutes % 60;
  return m ? `${h}h ${m}m` : `${h}h`;
}

function formatAgo(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return '';
  const delta = Date.now() - ms;
  if (delta < 45000) return 'just now';
  if (delta < 3600 * 1000) return `${Math.round(delta / 60000)}m ago`;
  if (delta < 24 * 3600 * 1000) return `${Math.round(delta / 3600000)}h ago`;
  return formatShortTime(value);
}

const integerFormat = new Intl.NumberFormat();
const compactFormat = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 });

function formatTokens(value) {
  const n = Number(value) || 0;
  return n >= 10000 ? compactFormat.format(n) : integerFormat.format(n);
}

function moneyAmount(money) {
  if (!money || money.amount === undefined || money.amount === null) return NaN;
  return Number(money.amount);
}

function formatMoney(money) {
  const amount = moneyAmount(money);
  if (Number.isNaN(amount)) return '';
  const currency = money.currency || 'USD';
  try {
    return new Intl.NumberFormat(undefined, {
      style: 'currency', currency, minimumFractionDigits: 2, maximumFractionDigits: amount > 0 && amount < 0.01 ? 4 : 2,
    }).format(amount);
  } catch {
    return `${amount} ${currency}`;
  }
}

// ISO 8601 duration ("PT15M", "P1DT2H", "PT90.5S") → milliseconds; NaN if unparseable.
function parseIsoDuration(value) {
  const match = /^P(?:(\d+(?:\.\d+)?)D)?(?:T(?:(\d+(?:\.\d+)?)H)?(?:(\d+(?:\.\d+)?)M)?(?:(\d+(?:\.\d+)?)S)?)?$/
    .exec(String(value || ''));
  if (!match || match[0] === 'P' || match[0] === 'PT') return NaN;
  const [, d, h, m, s] = match.map((part) => (part === undefined ? 0 : Number(part)));
  return (((d * 24 + h) * 60 + m) * 60 + s) * 1000;
}

function snippet(text, max = 90) {
  const value = String(text || '').replace(/\s+/g, ' ').trim();
  return value.length > max ? `${value.slice(0, max - 1)}…` : value;
}

// "C:\Users\me\AppData\Local\Temp\...\work\demo" → "work\demo" (full path goes in a tooltip).
function shortFolder(path) {
  const value = String(path || '');
  const parts = value.split(/[\\/]+/).filter(Boolean);
  if (parts.length <= 2) return value;
  const sep = value.includes('\\') ? '\\' : '/';
  return `…${sep}${parts.slice(-2).join(sep)}`;
}

// ---------- task (run) semantics ----------

function isActive(run) {
  return Boolean(run) && ACTIVE.has(run.status);
}

function awaitingInput(run) {
  return Boolean(run) && run.status === 'running' && Boolean(run.pendingQuestion);
}

function isBaseline(run) {
  return Boolean(run) && run.mode === 'a_prime';
}

function statusInfo(run) {
  if (awaitingInput(run)) return { key: 'input', label: 'Needs your answer', tone: 'warn', icon: 'question' };
  switch (run && run.status) {
    case 'pending': return { key: 'pending', label: 'Queued', tone: 'neutral', icon: 'clock' };
    case 'running': return { key: 'running', label: 'Working', tone: 'accent', icon: 'live' };
    case 'succeeded': return { key: 'succeeded', label: 'Done', tone: 'ok', icon: 'check' };
    case 'failed': return { key: 'failed', label: 'Failed', tone: 'bad', icon: 'x' };
    case 'stopped': return { key: 'stopped', label: 'Stopped', tone: 'neutral', icon: 'stop' };
    default: return { key: 'unknown', label: humanize(run && run.status) || 'Unknown', tone: 'neutral', icon: 'pending' };
  }
}

function statusBadge(className) {
  const node = el('span', null, `status ${className || ''}`.trim());
  const glyph = el('span', null, 'status-icon');
  const label = el('span', null, 'status-label');
  node.append(glyph, label);
  node._refs = { glyph, label };
  return node;
}

function updateStatusBadge(node, run, base) {
  const info = statusInfo(run);
  setClass(node, `status ${base || ''} tone-${info.tone} status-${info.key}`.replace(/\s+/g, ' ').trim());
  setIcon(node._refs.glyph, info.icon);
  setText(node._refs.label, info.label);
}

// Stopped by the owner is neutral, not an error: only failures show as problems.
function runProblem(run) {
  if (!run || !run.error) return null;
  if (run.status === 'failed') return { tone: 'bad', text: run.error };
  if (run.status === 'stopped' && run.error.trim().toLowerCase() === 'stopped') return null;
  return { tone: 'neutral', text: `${run.status === 'stopped' ? 'Stopped' : 'Note'}: ${run.error}` };
}

function runElapsedMs(run) {
  const start = toMs(run.createdAt);
  const end = run.completedAt ? toMs(run.completedAt) : Date.now();
  return end - start;
}

function actorIdFor(stageInfo, run) {
  if (!stageInfo || !stageInfo.actor) return null;
  if (stageInfo.actor === 'ant') return isBaseline(run) ? 'baseline-ant' : 'ide-ant';
  return stageInfo.actor;
}

function actorName(actorId) {
  return ACTORS[actorId] ? ACTORS[actorId].name : actorId;
}

// The live stage of an active task: RunMessage.currentPhase when the server sends it,
// else the last /progress we saw. Null when queued, finished, or unknown.
function currentStage(run, progress) {
  if (!isActive(run) || run.status === 'pending') return null;
  const fromRun = run.currentPhase;
  if (fromRun && STAGES[fromRun]) return fromRun;
  const fromProgress = progress && progress.phase;
  if (fromProgress && STAGES[fromProgress]) return fromProgress;
  return null;
}

function phaseLabel(key) {
  const phase = PHASES.find((p) => p.key === key);
  return phase ? phase.label : '';
}

// "Build · Ant editing" / "Verify · Running reference tests" / "Waiting for your answer".
function activityText(run, stage) {
  if (!isActive(run)) return '';
  if (awaitingInput(run)) return 'Waiting for your answer';
  if (run.status === 'pending') return 'Queued';
  if (!stage) return 'Starting';
  const info = STAGES[stage];
  const actor = actorIdFor(info, run);
  const doing = actor ? `${actorName(actor)} ${info.verb}` : info.doing;
  return `${phaseLabel(info.phase)} · ${doing}`;
}

// ---------- model / provider ----------

function providerName(provider) {
  if (!provider) return '';
  return PROVIDERS[String(provider).toLowerCase()] || String(provider);
}

function modelWhere(provider, host, location) {
  if (host) return String(host).replace(/^https?:\/\//, '').replace(/\/+$/, '');
  if (location) return String(location);
  return CLOUD_PROVIDERS.has(String(provider || '').toLowerCase()) ? 'cloud' : '';
}

function modelLine(modelId, provider, host, location) {
  return [modelId, providerName(provider), modelWhere(provider, host, location)].filter(Boolean).join(' · ');
}

// ---------- API ----------

async function api(path, options = {}) {
  const response = await fetch(path, {
    headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
    cache: 'no-store',
    ...options,
  });
  const body = response.status === 204 ? '' : await response.text();
  let data = null;
  if (body) {
    try { data = JSON.parse(body); } catch { data = null; }
  }
  if (!response.ok) {
    const error = new Error(errorMessage(data) || `${response.status} ${response.statusText}`);
    error.status = response.status;
    error.code = data && data.code ? String(data.code) : '';
    throw error;
  }
  return { status: response.status, data };
}

function errorMessage(data) {
  if (!data) return '';
  if (data.message) return data.message;
  if (data.errors) return Object.values(data.errors).flat().join(' ');
  return data.title || '';
}

// One request per resource at a time: a slow endpoint never stacks polls behind it.
const inFlight = new Map();

function getOnce(path) {
  if (inFlight.has(path)) return inFlight.get(path);
  const promise = api(path).finally(() => inFlight.delete(path));
  inFlight.set(path, promise);
  return promise;
}

// Runs async jobs with at most `limit` in flight.
async function runLimited(jobs, limit) {
  const queue = [...jobs];
  const workers = Array.from({ length: Math.min(limit, queue.length) }, async () => {
    while (queue.length > 0) {
      const job = queue.shift();
      try { await job(); } catch { /* side requests are best-effort */ }
    }
  });
  await Promise.all(workers);
}

function runPath(id, suffix = '') {
  return `/api/runs/${encodeURIComponent(id)}${suffix}`;
}

// ---------- app state ----------

const app = {
  runs: [],
  runsLoaded: false,
  projects: [],
  projectsSupported: null, // null = unknown, false = 404 on this host
  projectsCheckedAt: 0,
  systemModel: null,
  modelCheckedAt: 0,
  scope: null, // project id, or null for "Now" (all projects)
  taskId: null,
  tab: 'overview',
  recentLimit: RECENT_PAGE,
  progressById: new Map(), // last known /progress per task (never cleared by a 204)
  costById: new Map(), // agents totals per active task (for Now cards)
  costCheckedAt: 0,
  cancelRequested: new Set(), // tasks the owner cancelled that have not reached terminal yet
};

function projectById(id) {
  return app.projects.find((p) => p.projectId === id) || null;
}

function visibleProjects() {
  return app.projects.filter((p) => !p.archived);
}

function runProjectName(run) {
  if (!run) return '';
  if (run.projectName) return run.projectName;
  const project = run.projectId ? projectById(run.projectId) : null;
  return project ? project.name : '';
}

function scopedRuns() {
  if (!app.scope || !app.projectsSupported) return app.runs;
  return app.runs.filter((r) => r.projectId === app.scope);
}

function sortActive(runs) {
  return [...runs].sort((a, b) => {
    const ai = awaitingInput(a) ? 0 : 1;
    const bi = awaitingInput(b) ? 0 : 1;
    if (ai !== bi) return ai - bi;
    return toMs(b.createdAt) - toMs(a.createdAt);
  });
}

function sortRecent(runs) {
  return [...runs].sort((a, b) => toMs(b.completedAt || b.createdAt) - toMs(a.completedAt || a.createdAt));
}

// ---------- routing (hash: #project=<id>&task=<ULID>&tab=<tab>) ----------

const TABS = ['overview', 'steps', 'changes', 'verdict'];

function parseHash() {
  const raw = (location.hash || '').replace(/^#\/?/, '');
  const legacy = /^runs\/(.+)$/.exec(raw);
  const params = new URLSearchParams(legacy ? `task=${legacy[1]}` : raw);
  const task = params.get('task') || params.get('run');
  const tab = params.get('tab');
  return {
    project: params.get('project') || null,
    task: task || null,
    tab: TABS.includes(tab) ? tab : 'overview',
  };
}

function hashFor({ project, task, tab }) {
  const params = new URLSearchParams();
  if (project) params.set('project', project);
  if (task) params.set('task', task);
  if (task && tab && tab !== 'overview') params.set('tab', tab);
  const text = params.toString();
  return text ? `#${text}` : '#';
}

function navigate(target, { replace = false } = {}) {
  const hash = hashFor(target);
  if (replace) {
    history.replaceState(null, '', hash === '#' ? location.pathname + location.search : hash);
    applyRoute();
  } else if (location.hash === hash || (hash === '#' && !location.hash)) {
    applyRoute();
  } else {
    location.hash = hash;
  }
}

function applyRoute() {
  const route = parseHash();
  const badId = route.task && !TASK_ID.test(route.task);
  const taskId = badId ? null : route.task;
  app.scope = route.project;
  app.tab = route.tab;
  if (taskId !== app.taskId) selectTask(taskId);
  showError($('route-error'), badId ? 'That link does not point to a task, so you are on Now instead.' : '');
  renderAll();
  if (narrowLayout.matches) setDrawer(false);
}

// ---------- list + projects + model polling ----------

let listTimer = null;
let listBusy = false;

async function refreshList() {
  if (document.hidden || listBusy) return;
  listBusy = true;
  try {
    const now = Date.now();
    const jobs = [refreshRuns()];
    if (app.projectsSupported !== false ? now - app.projectsCheckedAt >= PROJECTS_POLL_MS
      : now - app.projectsCheckedAt >= MODEL_POLL_MS) jobs.push(refreshProjects());
    if (now - app.modelCheckedAt >= MODEL_POLL_MS) jobs.push(refreshSystemModel());
    await Promise.all(jobs);
    await refreshActiveExtras();
    renderAll();
  } finally {
    listBusy = false;
  }
}

async function refreshRuns() {
  try {
    const { data } = await getOnce('/api/runs');
    showError($('list-error'), '');
    app.runs = Array.isArray(data) ? data : [];
    app.runsLoaded = true;
  } catch (err) {
    showError($('list-error'), `Could not load tasks: ${err.message}`);
  }
}

async function refreshProjects() {
  app.projectsCheckedAt = Date.now();
  try {
    const { data } = await getOnce('/api/projects');
    app.projectsSupported = true;
    app.projects = Array.isArray(data) ? data : [];
  } catch (err) {
    if (err.status === 404) {
      app.projectsSupported = false;
      app.projects = [];
    }
    // Other failures keep the last known list.
  }
}

async function refreshSystemModel() {
  app.modelCheckedAt = Date.now();
  try {
    const { data } = await getOnce('/api/system/model');
    app.systemModel = data && data.modelId ? data : null;
  } catch (err) {
    if (err.status === 404) app.systemModel = null;
  }
}

// Per-active-task side data: the stage (only when the server does not send
// currentPhase) and, while the Now view is on screen, the cost so far.
async function refreshActiveExtras() {
  const active = app.runs.filter(isActive);
  const activeIds = new Set(active.map((r) => r.runId));
  [...app.progressById.keys()].forEach((id) => { if (!activeIds.has(id) && id !== app.taskId) app.progressById.delete(id); });
  [...app.costById.keys()].forEach((id) => { if (!activeIds.has(id)) app.costById.delete(id); });

  const jobs = [];
  active.forEach((run) => {
    if (run.status !== 'running' || run.currentPhase || run.runId === app.taskId) return;
    jobs.push(async () => {
      const { status, data } = await getOnce(runPath(run.runId, '/progress'));
      if (status === 200 && data) app.progressById.set(run.runId, data);
    });
  });

  const nowVisible = !app.taskId;
  if (nowVisible && Date.now() - app.costCheckedAt >= NOW_COST_POLL_MS) {
    app.costCheckedAt = Date.now();
    scopedRuns().filter(isActive).forEach((run) => {
      if (run.runId === app.taskId) return;
      jobs.push(async () => {
        const { status, data } = await getOnce(runPath(run.runId, '/agents'));
        if (status === 200 && data && data.totals) app.costById.set(run.runId, data.totals);
      });
    });
  }
  await runLimited(jobs, SIDE_REQUEST_CONCURRENCY);
}

function scheduleList() {
  if (listTimer) clearInterval(listTimer);
  listTimer = setInterval(refreshList, LIST_POLL_MS);
}

// ---------- keyed list sync (rows update in place; clicks never hit a detached node) ----------

const listNodes = new WeakMap();

function syncList(container, items, keyOf, create, update) {
  let nodes = listNodes.get(container);
  if (!nodes) { nodes = new Map(); listNodes.set(container, nodes); }
  const wanted = [];
  const keep = new Set();
  items.forEach((item) => {
    const key = String(keyOf(item));
    keep.add(key);
    let node = nodes.get(key);
    if (!node) { node = create(item); nodes.set(key, node); }
    update(node, item);
    wanted.push(node);
  });
  nodes.forEach((node, key) => {
    if (!keep.has(key)) { node.remove(); nodes.delete(key); }
  });
  wanted.forEach((node, i) => {
    if (container.children[i] !== node) container.insertBefore(node, container.children[i] || null);
  });
}

function resetList(container) {
  listNodes.delete(container);
  container.replaceChildren();
}

// ---------- sidebar: projects nav ----------

function renderProjects() {
  const supported = app.projectsSupported === true;
  setHidden($('new-project-button'), !supported);
  const allActive = app.runs.filter(isActive).length;
  const items = [{ projectId: '', name: 'Now', activeTaskCount: allActive, home: true }];
  if (supported) {
    visibleProjects().forEach((p) => {
      const count = app.runsLoaded && app.runs.some((r) => r.projectId !== undefined)
        ? app.runs.filter((r) => r.projectId === p.projectId && isActive(r)).length
        : Number(p.activeTaskCount) || 0;
      items.push({ ...p, activeTaskCount: count });
    });
  }
  syncList($('project-list'), items, (p) => p.projectId || '~now', createProjectItem, updateProjectItem);
}

function createProjectItem() {
  const li = el('li', null, 'project-item');
  const link = el('a', null, 'project-link');
  const name = el('span', null, 'project-name');
  const count = el('span', null, 'project-count');
  link.append(name, count);
  link.addEventListener('click', () => { if (narrowLayout.matches) setDrawer(false); });
  li.append(link);
  li._refs = { link, name, count };
  return li;
}

function updateProjectItem(li, project) {
  const { link, name, count } = li._refs;
  const selected = project.home ? !app.scope : app.scope === project.projectId;
  setAttr(link, 'href', project.home ? '#' : hashFor({ project: project.projectId }));
  setAttr(link, 'aria-current', selected && !app.taskId ? 'page' : selected ? 'true' : null);
  setClass(link, `project-link${selected ? ' is-selected' : ''}${project.home ? ' project-home' : ''}`);
  setText(name, project.name);
  setAttr(link, 'title', project.workingDir || null);
  const n = Number(project.activeTaskCount) || 0;
  setText(count, n > 0 ? String(n) : '');
  setHidden(count, n === 0);
  setAttr(count, 'aria-label', n > 0 ? `${n} active` : null);
}

// ---------- sidebar: task list ----------

function renderTaskList() {
  setHidden($('list-loading'), app.runsLoaded);
  if (!app.runsLoaded) return;
  const runs = scopedRuns();
  const active = sortActive(runs.filter(isActive));
  const recentAll = sortRecent(runs.filter((r) => !isActive(r)));
  const recent = recentAll.slice(0, app.recentLimit);
  const showProject = !app.scope && app.projectsSupported === true;

  setHidden($('active-group'), active.length === 0);
  setHidden($('recent-group'), recent.length === 0);
  syncList($('active-list'), active, (r) => r.runId, createTaskRow, (row, r) => updateTaskRow(row, r, showProject));
  syncList($('recent-list'), recent, (r) => r.runId, createTaskRow, (row, r) => updateTaskRow(row, r, showProject));

  const more = recentAll.length - recent.length;
  setHidden($('more-button'), more <= 0);
  setText($('more-button'), more > 0 ? `Show ${Math.min(more, RECENT_PAGE)} more` : '');

  const empty = runs.length === 0;
  setHidden($('list-empty'), !empty);
  setText($('list-empty'), empty ? (app.scope ? 'No tasks in this project yet.' : 'No tasks yet.') : '');
  const scopeProject = app.scope ? projectById(app.scope) : null;
  setText($('tasks-heading'), scopeProject ? `Tasks in ${scopeProject.name}` : 'Tasks');
}

function createTaskRow() {
  const li = el('li', null, 'task-item');
  const link = el('a', null, 'task-row');
  const top = el('span', null, 'task-row-top');
  const status = statusBadge('task-row-status');
  const when = el('span', null, 'task-row-when');
  top.append(status, when);
  const goal = el('span', null, 'task-row-goal');
  const meta = el('span', null, 'task-row-meta');
  link.append(top, goal, meta);
  link.addEventListener('click', () => { if (narrowLayout.matches) setDrawer(false); });
  li.append(link);
  li._refs = { link, status, when, goal, meta };
  return li;
}

function updateTaskRow(li, run, showProject) {
  const { link, status, when, goal, meta } = li._refs;
  const selected = run.runId === app.taskId;
  setAttr(link, 'href', hashFor({ project: app.scope, task: run.runId }));
  setAttr(link, 'aria-current', selected ? 'page' : null);
  setClass(link, `task-row${selected ? ' is-selected' : ''}`);
  updateStatusBadge(status, run, 'task-row-status');
  const active = isActive(run);
  setText(when, active ? formatDuration(runElapsedMs(run)) : formatAgo(run.completedAt || run.createdAt));
  setAttr(when, 'title', formatTime(run.createdAt));
  setText(goal, snippet(run.goal, 120) || '(no goal)');
  setAttr(goal, 'title', run.goal || null);
  const parts = [];
  if (showProject) parts.push(runProjectName(run));
  if (active && run.status !== 'pending') parts.push(activityText(run, currentStage(run, app.progressById.get(run.runId))));
  const text = parts.filter(Boolean).join(' · ');
  setText(meta, text);
  setHidden(meta, !text);
}

// ---------- Now view ----------

function renderNow() {
  const project = app.scope ? projectById(app.scope) : null;
  const runs = scopedRuns();
  const active = sortActive(runs.filter(isActive));
  const finished = sortRecent(runs.filter((r) => !isActive(r))).slice(0, NOW_FINISHED_MAX);
  const showProject = !app.scope && app.projectsSupported === true;

  setText($('now-title'), project ? project.name : 'Now');
  setHidden($('now-eyebrow'), !project);
  setText($('now-eyebrow'), project ? 'Project' : '');
  const meta = $('project-meta');
  if (project) {
    const bits = [shortFolder(project.workingDir)];
    if (project.channelId) bits.push(`Telegram: ${project.channelId}`);
    bits.push(project.defaultRunMode === 'a_prime' ? 'Baseline mode' : 'Governed');
    setText(meta, bits.join(' · '));
    setAttr(meta, 'title', project.workingDir || null);
  }
  setHidden(meta, !project);

  let sub = '';
  if (app.runsLoaded) {
    if (active.length === 0) sub = '';
    else {
      const projects = new Set(active.map((r) => r.projectId || r.workingDir));
      const waiting = active.filter(awaitingInput).length;
      sub = `${active.length} task${active.length === 1 ? '' : 's'} in progress`;
      if (!app.scope && app.projectsSupported && projects.size > 1) sub += ` across ${projects.size} projects`;
      if (waiting) sub += ` · ${waiting} need${waiting === 1 ? 's' : ''} your answer`;
    }
  }
  setText($('now-sub'), sub);
  setHidden($('now-sub'), !sub);

  syncList($('now-cards'), active, (r) => r.runId, createNowCard, (card, r) => updateNowCard(card, r, showProject));
  const empty = app.runsLoaded && active.length === 0;
  setHidden($('now-empty'), !empty);
  setText($('now-empty-text'), empty
    ? (project ? `Nothing is running in ${project.name}.` : 'Nothing is running right now.')
    : '');

  setHidden($('finished-section'), finished.length === 0);
  syncList($('finished-list'), finished, (r) => r.runId, createFinishedRow, (row, r) => updateFinishedRow(row, r, showProject));
}

function createNowCard() {
  const li = el('li', null, 'now-card');
  const link = el('a', null, 'now-card-link');
  const top = el('span', null, 'now-card-top');
  const project = el('span', null, 'now-card-project');
  const status = statusBadge('now-card-status');
  top.append(project, status);
  const goal = el('span', null, 'now-card-goal');
  const doing = el('span', null, 'now-card-doing');
  const who = el('span', null, 'now-card-who');
  const what = el('span', null, 'now-card-what');
  doing.append(who, what);
  const phases = el('span', null, 'mini-phases');
  phases.setAttribute('aria-hidden', 'true');
  const foot = el('span', null, 'now-card-foot');
  const elapsed = el('span', null, 'now-card-elapsed');
  const cost = el('span', null, 'now-card-cost');
  foot.append(elapsed, cost);
  link.append(top, goal, doing, phases, foot);
  li.append(link);
  li._refs = { link, project, status, goal, who, what, phases, elapsed, cost };
  return li;
}

function updateNowCard(li, run, showProject) {
  const r = li._refs;
  setAttr(r.link, 'href', hashFor({ project: app.scope, task: run.runId }));
  const projectName = showProject ? runProjectName(run) : '';
  setText(r.project, projectName || shortFolder(run.workingDir));
  setClass(r.project, `now-card-project${projectName ? '' : ' is-folder'}`);
  setAttr(r.project, 'title', run.workingDir || null);
  updateStatusBadge(r.status, run, 'now-card-status');
  setText(r.goal, snippet(run.goal, 160) || '(no goal)');

  const stage = currentStage(run, app.progressById.get(run.runId));
  const info = stage ? STAGES[stage] : null;
  const actor = actorIdFor(info, run);
  let who = 'No agent active';
  let what = activityText(run, stage);
  if (awaitingInput(run)) { who = 'You'; what = 'The agent is waiting for your answer'; }
  else if (run.status === 'pending') { who = 'Queued'; what = 'Waiting for a free runner'; }
  else if (actor) { who = actorName(actor); what = `${phaseLabel(info.phase)} · ${info.verb}`; }
  else if (info) { who = phaseLabel(info.phase); what = info.doing; }
  setText(r.who, who);
  setText(r.what, what);
  setClass(li, `now-card${actor ? ' has-agent' : ''}${awaitingInput(run) ? ' needs-input' : ''}`);

  const phases = isBaseline(run) ? BASELINE_PHASES : PHASES;
  const reached = info ? phases.findIndex((p) => p.key === info.phase) : -1;
  const sig = `${phases.length}:${reached}`;
  if (r.phases.dataset.sig !== sig) {
    r.phases.dataset.sig = sig;
    r.phases.replaceChildren(...phases.map((p, i) => el('span', null,
      `mini-phase ${i < reached ? 'is-done' : i === reached ? 'is-current' : 'is-upcoming'}`)));
  }

  setText(r.elapsed, formatDuration(runElapsedMs(run)));
  setAttr(r.elapsed, 'title', `Started ${formatTime(run.createdAt)}`);
  const totals = app.costById.get(run.runId) || (detail && detail.runId === run.runId && detail.agents ? detail.agents.totals : null);
  setText(r.cost, totals ? `${formatMoney(totals.cost)} so far` : '');
}

function createFinishedRow() {
  const li = el('li', null, 'finished-item');
  const link = el('a', null, 'finished-row');
  const status = statusBadge('finished-status');
  const goal = el('span', null, 'finished-goal');
  const meta = el('span', null, 'finished-meta');
  link.append(status, goal, meta);
  li.append(link);
  li._refs = { link, status, goal, meta };
  return li;
}

function updateFinishedRow(li, run, showProject) {
  const r = li._refs;
  setAttr(r.link, 'href', hashFor({ project: app.scope, task: run.runId }));
  updateStatusBadge(r.status, run, 'finished-status');
  setText(r.goal, snippet(run.goal, 110) || '(no goal)');
  const bits = [];
  if (showProject) bits.push(runProjectName(run));
  bits.push(formatAgo(run.completedAt || run.createdAt));
  const took = run.completedAt ? formatDuration(runElapsedMs(run)) : '';
  if (took) bits.push(`took ${took}`);
  setText(r.meta, bits.filter(Boolean).join(' · '));
}

// ---------- system model (sidebar header) ----------

function renderSystemModel() {
  const node = $('system-model');
  const m = app.systemModel;
  if (!m) { setHidden(node, true); return; }
  const where = m.location || modelWhere(m.provider, m.host);
  setText(node, `Model: ${m.modelId}${m.provider ? ` via ${providerName(m.provider)}` : ''}${where ? ` (${where})` : ''}`);
  const tip = [modelLine(m.modelId, m.provider, m.host, m.location)];
  if (m.fallback && m.fallback.modelId) {
    tip.push(`Fallback: ${modelLine(m.fallback.modelId, m.fallback.provider, m.fallback.host, m.fallback.location)}`);
  }
  if (m.escalation && m.escalation.enabled) {
    tip.push(`Escalation: ${[m.escalation.modelId, providerName(m.escalation.provider)].filter(Boolean).join(' via ')}`);
  }
  setAttr(node, 'title', tip.join('\n'));
  setHidden(node, false);
}

// ---------- page frame ----------

function renderAll() {
  renderSystemModel();
  renderProjects();
  renderTaskList();
  const showDetail = Boolean(app.taskId);
  setHidden($('now-view'), showDetail);
  setHidden($('detail'), !showDetail);
  if (!showDetail) renderNow();
  if (detail && detail.run) renderDetail(detail);
  renderTitles();
}

function renderTitles() {
  const run = detail && detail.run;
  const project = app.scope ? projectById(app.scope) : null;
  let title = project ? project.name : 'Now';
  if (app.taskId) title = run ? snippet(run.goal, 60) || 'Task' : 'Task';
  // Derived on every render from current state, so it clears as soon as no task is
  // parked on a question (including right after answering in this page).
  const waiting = (run && awaitingInput(run))
    || app.runs.some((r) => awaitingInput(r) && !(run && r.runId === run.runId));
  const prefix = waiting ? 'Input needed · ' : '';
  const full = `${prefix}${title} · ${BASE_TITLE}`;
  if (document.title !== full) document.title = full;
  setText($('topbar-title'), app.taskId ? 'Task' : title);
}

// ---------- detail state + polling ----------

let detail = null;
let detailTimer = null;
let generation = 0;
let lastAnnounced = '';

function newDetailState(runId) {
  return {
    runId,
    run: null,
    progress: null,
    ledger: [],
    agents: null,
    contract: null,
    acceptance: null,
    diff: null,
    contractTries: 0,
    acceptanceTries: 0,
    diffTries: 0,
    terminalSeen: false,
    finalRefreshDone: false,
    done: false,
    busy: false,
    renderedLedgerKey: '',
    renderedDiff: undefined,
    lastStatusKey: '',
  };
}

function stopDetailPolling() {
  if (detailTimer) clearTimeout(detailTimer);
  detailTimer = null;
  generation += 1;
}

function scheduleDetail(delay = DETAIL_POLL_MS) {
  if (detailTimer) clearTimeout(detailTimer);
  const gen = generation;
  detailTimer = setTimeout(() => pollDetail(gen), delay);
}

async function pollDetail(gen) {
  detailTimer = null;
  const state = detail;
  if (gen !== generation || !state || state.busy || state.done) return;
  if (document.hidden) return; // resumed by visibilitychange
  state.busy = true;
  try {
    await pollDetailOnce(state, gen);
  } finally {
    state.busy = false;
  }
}

function lateArtifactsPending(state) {
  const acceptance = !state.acceptance && !isBaseline(state.run) && state.acceptanceTries < LATE_ARTIFACT_ATTEMPTS;
  const diff = !state.diff && state.diffTries < LATE_ARTIFACT_ATTEMPTS;
  return { acceptance, diff };
}

async function pollDetailOnce(state, gen) {
  const id = state.runId;
  const firstLook = !state.run;
  const terminal = state.run && !isActive(state.run);
  // Live (or the one final refresh after reaching terminal): everything. After that,
  // only the late artifacts (acceptance / diff) until they arrive or retries run out.
  const coreWanted = !terminal || !state.finalRefreshDone;

  const wants = {};
  if (coreWanted) {
    wants.run = getOnce(runPath(id));
    wants.progress = getOnce(runPath(id, '/progress'));
    wants.ledger = getOnce(runPath(id, '/ledger'));
    wants.agents = getOnce(runPath(id, '/agents'));
  }
  if (!state.contract && state.contractTries < LATE_ARTIFACT_ATTEMPTS) wants.contract = getOnce(runPath(id, '/contract'));
  const late = firstLook ? { acceptance: true, diff: true } : terminal ? lateArtifactsPending(state) : {};
  if (late.acceptance) wants.acceptance = getOnce(runPath(id, '/acceptance'));
  if (late.diff) wants.diff = getOnce(runPath(id, '/diff'));

  const keys = Object.keys(wants);
  const settled = await Promise.allSettled(keys.map((k) => wants[k]));
  if (gen !== generation || detail !== state) return; // a different task is selected now

  let failure = null;
  keys.forEach((key, i) => {
    const result = settled[i];
    if (result.status === 'fulfilled') {
      const value = result.value.data;
      const empty = result.value.status === 204 || value === null;
      if (key === 'contract' && empty && terminal) state.contractTries += 1;
      if (!empty) {
        if (key === 'ledger') state.ledger = Array.isArray(value) ? value : [];
        else state[key] = value;
      }
      // 204 for progress/agents/ledger keeps the last known value: the engine's
      // atomic swap can make a document briefly unreadable; it never disappears.
    } else if (key === 'contract' && result.reason && result.reason.status === 404) {
      if (terminal) state.contractTries += 1; // not sealed yet: keep asking while live
    } else if (!failure) {
      failure = { key, error: result.reason };
    }
  });
  if (!firstLook && terminal) {
    if (late.acceptance && !state.acceptance) state.acceptanceTries += 1;
    if (late.diff && !state.diff) state.diffTries += 1;
  }

  if (failure && failure.key === 'run') {
    const notFound = failure.error.status === 404;
    showError($('detail-error'), notFound ? 'This task does not exist on this host.' : `Could not load the task: ${failure.error.message}`);
    if (notFound) { setHidden($('detail-body'), true); state.done = true; return; }
  } else if (failure) {
    showError($('detail-error'), `Could not load ${failure.key}: ${failure.error.message}`);
  } else {
    showError($('detail-error'), '');
  }

  if (state.run) {
    if (state.progress) app.progressById.set(state.runId, state.progress);
    if (!isActive(state.run)) {
      if (firstLook && Date.now() - toMs(state.run.completedAt) > FINAL_AFTER_MS) {
        // Finished long before we looked: everything it will ever write is on disk.
        state.finalRefreshDone = true;
        state.acceptanceTries = LATE_ARTIFACT_ATTEMPTS;
        state.diffTries = LATE_ARTIFACT_ATTEMPTS;
        state.contractTries = LATE_ARTIFACT_ATTEMPTS;
      } else if (state.terminalSeen && coreWanted) {
        state.finalRefreshDone = true;
      }
      state.terminalSeen = true;
    }
    replaceRunInList(state.run);
    renderDetail(state);
    renderTaskList();
    renderProjects();
    renderTitles();
  }

  if (state.run && !isActive(state.run) && state.finalRefreshDone) {
    const pending = lateArtifactsPending(state);
    const contractPending = !state.contract && state.contractTries < LATE_ARTIFACT_ATTEMPTS;
    if (!pending.acceptance && !pending.diff && !contractPending) {
      state.done = true;
      renderDetail(state); // settle "checking…" texts into their final empty states
      return;
    }
  }
  scheduleDetail();
}

function replaceRunInList(run) {
  const index = app.runs.findIndex((r) => r.runId === run.runId);
  if (index >= 0) app.runs[index] = { ...app.runs[index], ...run };
}

function selectTask(taskId) {
  stopDetailPolling();
  app.taskId = taskId;
  lastAnnounced = '';
  resetList($('agents'));
  resetList($('checks'));
  resetList($('timeline'));
  $('changes').replaceChildren();
  $('verdict').replaceChildren();
  $('pipeline').replaceChildren();
  $('detail-facts').replaceChildren();
  $('crumbs').replaceChildren();
  showError($('answer-error'), '');
  showError($('detail-error'), '');
  $('answer').value = '';
  setCancelConfirm(false);
  setHidden($('detail-body'), true);
  detail = taskId ? newDetailState(taskId) : null;
  if (taskId) {
    pollDetail(generation);
    if (narrowLayout.matches) $('detail').focus({ preventScroll: true });
  }
}

// ---------- detail rendering ----------

function renderDetail(state) {
  if (!state.run || detail !== state) return;
  setHidden($('detail-body'), false);
  renderCrumbs(state);
  renderSummary(state);
  renderQuestion(state);
  renderPipeline(state);
  renderTabs(state);
  renderAgents(state);
  renderChecks(state);
  renderLimits(state);
  renderTimeline(state);
  renderChanges(state);
  renderVerdict(state);
  announce(state);
}

function announce(state) {
  const info = statusInfo(state.run);
  const key = info.key;
  if (state.lastStatusKey && state.lastStatusKey !== key) {
    const text = key === 'input' ? 'The agent is asking you a question.' : `Task status: ${info.label}.`;
    if (text !== lastAnnounced) { $('announcer').textContent = text; lastAnnounced = text; }
  }
  state.lastStatusKey = key;
}

function renderCrumbs(state) {
  const run = state.run;
  const crumbs = [{ label: 'Now', href: '#' }];
  const projectId = run.projectId || app.scope;
  const project = projectId && app.projectsSupported ? projectById(projectId) : null;
  if (project || run.projectName) {
    crumbs.push({ label: project ? project.name : run.projectName, href: project ? hashFor({ project: project.projectId }) : null });
  }
  crumbs.push({ label: 'Task', current: true });
  const sig = JSON.stringify(crumbs);
  const list = $('crumbs');
  if (list.dataset.sig === sig) return;
  list.dataset.sig = sig;
  list.replaceChildren(...crumbs.map((c) => {
    const li = el('li', null, 'crumb');
    if (c.current) {
      li.append(el('span', c.label, 'crumb-current'));
      li.lastChild.setAttribute('aria-current', 'page');
    } else if (c.href) {
      const a = el('a', c.label, 'crumb-link');
      a.href = c.href;
      li.append(a);
    } else {
      li.append(el('span', c.label));
    }
    return li;
  }));
}

function renderSummary(state) {
  const { run, contract } = state;
  const holder = $('detail-status');
  if (!holder.firstChild) holder.append(statusBadge('summary-status-badge'));
  updateStatusBadge(holder.firstChild, run, 'summary-status-badge');

  setText($('detail-title'), run.goal || '(no goal)');
  const stage = currentStage(run, state.progress);
  const active = isActive(run);
  if (!active) app.cancelRequested.delete(run.runId);
  const stopping = active && app.cancelRequested.has(run.runId);
  const activity = stopping
    ? (run.status === 'pending' ? 'Cancel requested — it stops as soon as a runner picks it up' : 'Stopping — cancel requested')
    : activityText(run, stage);
  setText($('detail-activity'), activity);
  setClass($('detail-activity'), `summary-activity${awaitingInput(run) ? ' tone-warn' : ''}`);
  setHidden($('detail-activity'), !activity);

  const confirmOpen = !$('cancel-confirm').hidden;
  setHidden($('cancel-button'), !active || confirmOpen || stopping);
  if (!active && confirmOpen) setCancelConfirm(false);
  setAttr($('copy-id'), 'title', `Task ID ${run.runId} — click to copy`);

  const facts = [];
  const projectName = runProjectName(run);
  if (projectName || run.workingDir) {
    facts.push({ key: 'project', text: [projectName, shortFolder(run.workingDir)].filter(Boolean).join(' · '), title: run.workingDir });
  }
  const checks = checkSummary(state);
  if (checks.total > 0) {
    facts.push({ key: 'checks', text: `${checks.passed} of ${checks.total} checks ${active ? 'passing' : 'passed'}`, tone: checks.failed > 0 && !active ? 'bad' : '' });
  }
  const spentMoney = state.agents && state.agents.totals ? state.agents.totals.cost : null;
  if (contract && contract.costBudget) {
    const spent = spentMoney || { amount: 0, currency: contract.costBudget.currency };
    const ratio = moneyAmount(spent) / moneyAmount(contract.costBudget);
    facts.push({ key: 'cost', text: `${formatMoney(spent)} of ${formatMoney(contract.costBudget)}`, title: 'Cost so far of the cost budget', tone: ratio >= 0.8 ? 'warn' : '' });
  } else if (spentMoney) {
    facts.push({ key: 'cost', text: `${formatMoney(spentMoney)} spent` });
  }
  const timeoutMs = contract ? parseIsoDuration(contract.timeout) : NaN;
  const elapsed = runElapsedMs(run);
  if (Number.isFinite(timeoutMs)) {
    facts.push({ key: 'time', text: `${formatDuration(elapsed)} of ${formatLimit(timeoutMs)}`, title: active ? 'Elapsed of the time limit' : 'Took, of the time limit', tone: active && elapsed / timeoutMs >= 0.8 ? 'warn' : '' });
  } else {
    facts.push({ key: 'time', text: `${active ? '' : 'Took '}${formatDuration(elapsed)}` });
  }
  if (isBaseline(run)) facts.push({ key: 'mode', text: 'Baseline (ungoverned)', title: 'Runs without the Critic and Grader' });
  facts.push({ key: 'started', text: `Started ${formatShortTime(run.createdAt)}`, title: formatTime(run.createdAt) });

  syncList($('detail-facts'), facts, (f) => f.key, (f) => el('li', null, `fact fact-${f.key}`), (li, f) => {
    setText(li, f.text);
    setAttr(li, 'title', f.title || null);
    setClass(li, `fact fact-${f.key}${f.tone ? ` tone-${f.tone}` : ''}`);
  });

  const problem = runProblem(run);
  const node = $('run-problem');
  setText(node, problem ? problem.text : '');
  setClass(node, `problem tone-${problem ? problem.tone : 'neutral'}`);
  setHidden(node, !problem);
}

function renderQuestion(state) {
  const hasQuestion = awaitingInput(state.run);
  setHidden($('question-panel'), !hasQuestion);
  setText($('question-text'), hasQuestion ? state.run.pendingQuestion : '');
}

// ---- pipeline (4 phases + end marker) ----

function phaseMarks(progress) {
  const history = progress && Array.isArray(progress.history) ? progress.history : [];
  return history.filter((m) => m && typeof m.phase === 'string');
}

// Terminal authority is the TASK STATUS, not progress.json — progress can be stale
// (a refused resume leaves the last pre-crash stage).
function computePipeline(state) {
  const { run } = state;
  const phases = isBaseline(run) ? BASELINE_PHASES : PHASES;
  const marks = phaseMarks(state.progress);
  const active = isActive(run);
  const finishedMark = marks.find((m) => m.phase === 'finished');

  const firstStart = new Map();
  const lastStage = new Map();
  const markPhase = (m) => (STAGES[m.phase] ? STAGES[m.phase].phase : null);
  marks.forEach((m) => {
    const key = markPhase(m);
    if (!key) return;
    if (!firstStart.has(key)) firstStart.set(key, toMs(m.startedAt));
    lastStage.set(key, m.phase);
  });

  let reached = -1;
  phases.forEach((p, i) => { if (firstStart.has(p.key)) reached = i; });
  const liveStage = currentStage(run, state.progress);
  if (active && liveStage) {
    const idx = phases.findIndex((p) => p.key === STAGES[liveStage].phase);
    if (idx > reached) reached = idx;
  }
  if (reached === -1 && run.status === 'running') reached = 0;

  const endOfPhase = (i) => {
    for (let k = i + 1; k < phases.length; k += 1) {
      if (firstStart.has(phases[k].key)) return firstStart.get(phases[k].key);
    }
    if (finishedMark) return toMs(finishedMark.startedAt);
    const terminalMark = marks.find((m) => TERMINAL_PHASES.has(m.phase));
    if (terminalMark) return toMs(terminalMark.startedAt);
    if (!active && run.completedAt) return toMs(run.completedAt);
    return active ? Date.now() : NaN;
  };

  const items = phases.map((p, i) => {
    const start = firstStart.get(p.key);
    let duration = start !== undefined ? endOfPhase(i) - start : NaN;
    let status;
    if (run.status === 'pending') status = 'upcoming';
    else if (active) {
      if (i < reached) status = firstStart.has(p.key) ? 'done' : 'skipped';
      else if (i === reached) status = awaitingInput(run) ? 'paused' : 'current';
      else status = 'upcoming';
      if (i === reached && start === undefined) duration = runElapsedMs(run);
    } else if (reached === -1) {
      status = run.status === 'succeeded' ? 'done' : i === 0 ? (run.status === 'failed' ? 'failed' : 'stopped') : 'not-reached';
    } else if (i < reached) {
      status = firstStart.has(p.key) ? 'done' : 'skipped';
    } else if (i === reached) {
      if (finishedMark || run.status === 'succeeded') status = 'done';
      else status = run.status === 'failed' ? 'failed' : 'stopped';
    } else {
      status = finishedMark || run.status === 'succeeded' ? 'skipped' : 'not-reached';
    }
    return { ...p, status, duration, stage: lastStage.get(p.key) };
  });

  let end;
  if (active) end = { status: 'upcoming', label: 'Finish' };
  else if (run.status === 'succeeded') end = { status: 'done', label: 'Done' };
  else if (run.status === 'failed') end = { status: 'failed', label: 'Failed' };
  else end = { status: 'stopped', label: 'Stopped' };
  return { items, end, liveStage };
}

const PHASE_ICON = {
  done: 'check', current: 'live', paused: 'question', upcoming: 'pending',
  failed: 'x', stopped: 'stop', skipped: 'skip', 'not-reached': 'pending',
};
const PHASE_STATE_TEXT = {
  done: 'done', current: 'in progress', paused: 'waiting for you', upcoming: 'not started',
  failed: 'failed here', stopped: 'stopped here', skipped: 'skipped', 'not-reached': 'not reached',
};

function phaseSub(item, state) {
  if (item.status === 'current') {
    const info = STAGES[state.liveStage || item.stage];
    const actor = actorIdFor(info, state.run);
    const who = actor ? actorName(actor) : info ? info.doing : '';
    return [who, formatDuration(item.duration)].filter(Boolean).join(' · ');
  }
  if (item.status === 'paused') return 'Waiting for you';
  if (item.status === 'done') return formatDuration(item.duration);
  if (item.status === 'skipped') return 'Skipped';
  if (item.status === 'failed') return 'Failed here';
  if (item.status === 'stopped') return 'Stopped here';
  return '';
}

function renderPipeline(state) {
  const { items, end, liveStage } = computePipeline(state);
  const ctx = { run: state.run, liveStage };
  const all = [...items.map((item) => ({ ...item, sub: phaseSub(item, ctx) })),
    { key: 'end', label: end.label, status: end.status, sub: '', end: true }];
  syncList($('pipeline'), all, (p) => p.key, createPhaseItem, updatePhaseItem);
}

function createPhaseItem() {
  const li = el('li', null, 'phase');
  const marker = el('span', null, 'phase-marker');
  const text = el('span', null, 'phase-text');
  const label = el('span', null, 'phase-label');
  const state = srOnly('');
  const sub = el('span', null, 'phase-sub');
  text.append(label, state, sub);
  li.append(marker, text);
  li._refs = { marker, label, state, sub };
  return li;
}

function updatePhaseItem(li, item) {
  const r = li._refs;
  setClass(li, `phase phase-${item.status}${item.end ? ' phase-end' : ''}`);
  setAttr(li, 'aria-current', item.status === 'current' || item.status === 'paused' ? 'step' : null);
  setIcon(r.marker, item.end ? (item.status === 'upcoming' ? 'flag' : PHASE_ICON[item.status]) : PHASE_ICON[item.status]);
  setText(r.label, item.label);
  // The visible sub already says "Failed here" / "Waiting for you" / "Skipped".
  const spoken = item.end || ['failed', 'stopped', 'paused', 'skipped'].includes(item.status) ? '' : `: ${PHASE_STATE_TEXT[item.status]}`;
  setText(r.state, spoken);
  setText(r.sub, item.sub);
  setHidden(r.sub, !item.sub);
}

// ---- tabs ----

function tabAvailability(state) {
  const verdictReady = Boolean(state.acceptance || state.run.outcome);
  return { overview: true, steps: true, changes: true, verdict: verdictReady };
}

function renderTabs(state) {
  const available = tabAvailability(state);
  let tab = app.tab;
  if (!available[tab]) tab = 'overview';
  TABS.forEach((name) => {
    const button = $(`tab-${name}`);
    const selected = name === tab;
    setAttr(button, 'aria-selected', selected ? 'true' : 'false');
    setAttr(button, 'tabindex', selected ? '0' : '-1');
    setAttr(button, 'aria-disabled', available[name] ? null : 'true');
    setAttr(button, 'title', available[name] ? null : 'Available once the task has a result');
    setClass(button, `tab${selected ? ' is-selected' : ''}${available[name] ? '' : ' is-disabled'}`);
    setHidden($(`panel-${name}`), !selected);
  });

  const steps = state.ledger.length;
  setText($('steps-count'), steps > 0 ? ` (${steps})` : '');
  const files = state.diff && Array.isArray(state.diff.entries) ? state.diff.entries.length : 0;
  setText($('changes-count'), files > 0 ? ` (${files})` : '');
}

function selectTab(name, { focus = false } = {}) {
  if (!detail || !detail.run) return;
  if (!tabAvailability(detail)[name]) return;
  app.tab = name;
  history.replaceState(null, '', hashFor({ project: app.scope, task: app.taskId, tab: name }));
  renderTabs(detail);
  if (focus) $(`tab-${name}`).focus();
}

function onTabKey(event) {
  const order = TABS.filter((t) => detail && detail.run && tabAvailability(detail)[t]);
  const current = order.indexOf(app.tab);
  let next = null;
  if (event.key === 'ArrowRight') next = order[(current + 1) % order.length];
  else if (event.key === 'ArrowLeft') next = order[(current - 1 + order.length) % order.length];
  else if (event.key === 'Home') next = order[0];
  else if (event.key === 'End') next = order[order.length - 1];
  if (next) { event.preventDefault(); selectTab(next, { focus: true }); }
}

// ---- overview: agents ----

function actorPhaseIndex(actorId) {
  const actor = ACTORS[actorId];
  return actor ? PHASES.findIndex((p) => p.key === actor.phase) : -1;
}

function agentState(agent, state, liveActor) {
  const { run } = state;
  if (!isActive(run)) return 'done';
  if (agent.actorId === liveActor) return 'working';
  const stage = currentStage(run, state.progress);
  const current = stage ? PHASES.findIndex((p) => p.key === STAGES[stage].phase) : -1;
  const mine = actorPhaseIndex(agent.actorId);
  if (mine >= 0 && current > mine) return 'done';
  return 'waiting';
}

function renderAgents(state) {
  const agents = state.agents && Array.isArray(state.agents.agents) ? [...state.agents.agents] : [];
  const stage = awaitingInput(state.run) ? null : currentStage(state.run, state.progress);
  const live = stage ? actorIdFor(STAGES[stage], state.run) : null;
  if (live && !agents.some((a) => a.actorId === live)) agents.push({ actorId: live, placeholder: true });

  syncList($('agents'), agents, (a) => a.actorId, createAgentRow, (row, a) => updateAgentRow(row, a, agentState(a, state, live)));
  const empty = agents.length === 0;
  setHidden($('agents-empty'), !empty);
  setText($('agents-empty'), empty ? (isActive(state.run) ? 'No agent has started yet.' : 'No agent activity was recorded.') : '');

  const totals = state.agents && state.agents.totals;
  setText($('agents-totals'), totals && totals.calls > 0
    ? `${formatMoney(totals.cost)} · ${formatDuration(totals.totalDurationMs)} model time`
    : '');
}

function createAgentRow() {
  const li = el('li', null, 'agent');
  const details = el('details', null, 'agent-details');
  const summary = el('summary', null, 'agent-row');
  const who = el('span', null, 'agent-who');
  const name = el('span', null, 'agent-name');
  const role = el('span', null, 'agent-role');
  const model = el('span', null, 'agent-model');
  who.append(name, role, model);
  const stateNode = el('span', null, 'agent-state');
  const stateIcon = el('span', null, 'agent-state-icon');
  const stateText = el('span', null, 'agent-state-text');
  stateNode.append(stateIcon, stateText);
  const cost = el('span', null, 'agent-cost');
  const time = el('span', null, 'agent-time');
  summary.append(who, stateNode, cost, time);
  const more = el('dl', null, 'agent-more');
  details.append(summary, more);
  li.append(details);
  li._refs = { name, role, model, stateNode, stateIcon, stateText, cost, time, more };
  return li;
}

const AGENT_STATE = {
  working: { label: 'Working', icon: 'live' },
  waiting: { label: 'Waiting', icon: 'pending' },
  done: { label: 'Done', icon: 'check' },
};

function updateAgentRow(li, agent, agentStatus) {
  const r = li._refs;
  const known = ACTORS[agent.actorId] || { name: agent.actorId, role: 'Agent' };
  setClass(li, `agent agent-${agentStatus}`);
  setText(r.name, known.name);
  setText(r.role, known.role);
  const shown = AGENT_STATE[agentStatus];
  setClass(r.stateNode, `agent-state agent-state-${agentStatus}`);
  setIcon(r.stateIcon, shown.icon);
  setText(r.stateText, shown.label);

  // Which model this agent uses (AB#822; hidden when the server does not report it).
  const lastModel = agent.lastModelId
    ? modelLine(agent.lastModelId, agent.lastProvider, agent.lastHost)
    : Array.isArray(agent.models) && agent.models.length > 0
      ? modelLine(agent.models[agent.models.length - 1].modelId, agent.models[agent.models.length - 1].provider, agent.models[agent.models.length - 1].host)
      : '';
  setText(r.model, lastModel ? `${agentStatus === 'working' ? 'Using ' : ''}${lastModel}` : '');
  setHidden(r.model, !lastModel);

  if (agent.placeholder) {
    setText(r.cost, '');
    setText(r.time, 'starting');
    if (r.more.dataset.sig !== 'placeholder') {
      r.more.dataset.sig = 'placeholder';
      r.more.replaceChildren(el('dt', 'Activity'), el('dd', 'No finished model call yet.'));
    }
    return;
  }
  setText(r.cost, formatMoney(agent.cost));
  setText(r.time, formatDuration(agent.totalDurationMs));
  setAttr(r.time, 'title', 'Model time');

  const sig = JSON.stringify([agent.calls, agent.inputTokens, agent.outputTokens, agent.cacheReadTokens,
    agent.cacheCreationTokens, agent.lastCallAt, agent.lastStepNumber, agent.models]);
  if (r.more.dataset.sig === sig) return;
  r.more.dataset.sig = sig;
  const rows = [];
  const add = (term, value) => { if (value) rows.push(el('dt', term), el('dd', value)); };
  add('Attempts', `${integerFormat.format(agent.calls)} (including retries)`);
  add('Tokens', `${formatTokens(agent.inputTokens)} in · ${formatTokens(agent.outputTokens)} out`);
  if (agent.cacheReadTokens || agent.cacheCreationTokens) {
    add('Cache', `${formatTokens(agent.cacheReadTokens)} read · ${formatTokens(agent.cacheCreationTokens)} written`);
  }
  add('Last active', `${formatAgo(agent.lastCallAt)}${agent.lastStepNumber > 0 ? ` · step ${agent.lastStepNumber}` : ''}`);
  if (Array.isArray(agent.models) && agent.models.length > 0) {
    agent.models.forEach((m) => {
      add('Model', `${modelLine(m.modelId, m.provider, m.host)} — ${integerFormat.format(m.calls || 0)} attempt${m.calls === 1 ? '' : 's'}${m.cost ? `, ${formatMoney(m.cost)}` : ''}`);
    });
  }
  r.more.replaceChildren(...rows);
}

// ---- overview: checks ----

function criterionStatuses(state) {
  const statuses = new Map();
  const outcome = state.run.outcome;
  if (outcome && Array.isArray(outcome.successCriteria) && outcome.successCriteria.length > 0) {
    outcome.successCriteria.forEach((c) => statuses.set(c.criterionId, String(c.status).toLowerCase()));
    return statuses;
  }
  for (let i = state.ledger.length - 1; i >= 0; i -= 1) {
    const verification = state.ledger[i].verificationResult;
    const results = verification && Array.isArray(verification.criteriaResults) ? verification.criteriaResults : [];
    if (results.length > 0) {
      results.forEach((c) => statuses.set(c.criterionId, String(c.status).toLowerCase()));
      break;
    }
  }
  return statuses;
}

function checkSummary(state) {
  const criteria = state.contract && Array.isArray(state.contract.criteria) ? state.contract.criteria : [];
  const statuses = criterionStatuses(state);
  let passed = 0;
  let failed = 0;
  criteria.forEach((c) => {
    const s = statuses.get(c.id);
    if (s === 'pass') passed += 1;
    else if (s === 'fail') failed += 1;
  });
  return { total: criteria.length, passed, failed, statuses, criteria };
}

function renderChecks(state) {
  const summary = checkSummary(state);
  setText($('checks-count'), summary.total > 0 ? `${summary.passed} of ${summary.total} passed` : '');
  syncList($('checks'), summary.criteria, (c) => c.id, createCheckRow, (row, c) => updateCheckRow(row, c, summary.statuses.get(c.id)));
  let empty = '';
  if (summary.total === 0) {
    empty = state.contract ? 'This task has no checks.' : isActive(state.run) ? 'Checks appear once planning is done.' : 'No checks were recorded.';
  }
  setText($('checks-empty'), empty);
  setHidden($('checks-empty'), !empty);
}

function createCheckRow() {
  const li = el('li', null, 'check');
  const mark = el('span', null, 'check-icon');
  const body = el('span', null, 'check-body');
  const title = el('span', null, 'check-title');
  const meta = el('span', null, 'check-meta');
  body.append(title, meta);
  const status = el('span', null, 'check-status');
  li.append(mark, body, status);
  li._refs = { mark, title, meta, status };
  return li;
}

function updateCheckRow(li, criterion, status) {
  const r = li._refs;
  const key = status === 'pass' ? 'passed' : status === 'fail' ? 'failed' : 'open';
  setClass(li, `check check-${key}`);
  setIcon(r.mark, key === 'passed' ? 'check' : key === 'failed' ? 'x' : 'pending');
  setText(r.title, criterion.description || criterion.id);
  const meta = [CHECK_KINDS[criterion.checkKind] || humanize(criterion.checkKind)];
  if (criterion.holdout) meta.push('hidden from the agent');
  setText(r.meta, meta.filter(Boolean).join(' · '));
  setAttr(r.meta, 'title', criterion.holdout ? 'Withheld from the agent; only the Critic evaluates it.' : null);
  setText(r.status, key === 'passed' ? 'Passed' : key === 'failed' ? 'Failed' : 'Not checked yet');
}

function renderLimits(state) {
  const { contract, run } = state;
  const node = $('limits');
  if (!contract) { setText(node, ''); setHidden(node, true); return; }
  const steps = Math.max(state.ledger.length, run.outcome ? Number(run.outcome.totalSteps) || 0 : 0);
  const parts = [];
  if (!isBaseline(run)) parts.push(`${steps} of ${contract.maxSteps} steps used`);
  if (contract.tokenBudget) parts.push(`token budget ${integerFormat.format(contract.tokenBudget)}`);
  setText(node, parts.join(' · '));
  setHidden(node, parts.length === 0);
}

// ---- steps (timeline) ----

function actionTarget(action) {
  const input = action && action.input && typeof action.input === 'object' ? action.input : {};
  if (typeof input.path === 'string') return input.path;
  if (typeof input.directory === 'string') return input.directory;
  if (typeof input.question === 'string') return snippet(input.question, 80);
  return '';
}

function stringify(value) {
  if (value === undefined || value === null) return '';
  const text = typeof value === 'string' ? value : JSON.stringify(value, null, 2);
  return text.length > OUTPUT_MAX_CHARS ? `${text.slice(0, OUTPUT_MAX_CHARS)}\n… (${text.length - OUTPUT_MAX_CHARS} more characters)` : text;
}

function renderTimeline(state) {
  const entries = state.ledger;
  let empty = '';
  if (entries.length === 0) {
    if (isBaseline(state.run)) empty = 'Baseline tasks do not record steps.';
    else empty = isActive(state.run) ? 'No steps yet.' : 'No steps were recorded.';
  }
  setText($('steps-empty'), empty);
  setHidden($('steps-empty'), !empty);
  const key = `${entries.length}:${entries.length ? entries[entries.length - 1].finishedAt : ''}`;
  if (key === state.renderedLedgerKey) return;
  state.renderedLedgerKey = key;
  // Keyed by step number: an expanded step stays expanded across polls.
  syncList($('timeline'), [...entries].reverse(), (e) => e.stepNumber, createStepRow, updateStepRow);
}

function createStepRow(entry) {
  const li = el('li', null, 'step');
  li.value = entry.stepNumber;
  const details = el('details', null, 'step-details');
  const summary = el('summary', null, 'step-row');
  details.append(summary, el('div', null, 'step-body'));
  li.append(details);
  li._refs = { summary, body: details.lastChild };
  return li;
}

function updateStepRow(li, entry) {
  const sig = `${entry.finishedAt}:${entry.actualResult && entry.actualResult.status}`;
  if (li.dataset.sig === sig) return;
  li.dataset.sig = sig;
  const action = entry.chosenAction || {};
  const result = entry.actualResult || {};
  const verification = entry.verificationResult || {};
  const failed = String(result.status || '').toLowerCase() === 'error';

  const { summary, body } = li._refs;
  setClass(li, `step${failed ? ' step-failed' : ''}`);
  const no = el('span', `${entry.stepNumber}`, 'step-no');
  const what = el('span', null, 'step-what');
  const target = actionTarget(action);
  const label = (!target && ACTION_LABELS_NO_TARGET[action.kind]) || ACTION_LABELS[action.kind] || humanize(action.kind) || 'Action';
  what.append(el('span', label, 'step-action'));
  if (target) what.append(el('span', target, 'step-target'));
  const flags = el('span', null, 'step-flags');
  if (failed) {
    const flag = el('span', null, 'step-flag tone-bad');
    flag.append(icon('x'), el('span', 'Failed'));
    flags.append(flag);
  }
  const vStatus = String(verification.status || '').toLowerCase();
  if (vStatus === 'fail' || vStatus === 'partial') {
    flags.append(el('span', vStatus === 'fail' ? 'Checks failing' : 'Some checks failing', 'step-flag tone-warn'));
  }
  const g1 = entry.gate1Verdict && String(entry.gate1Verdict.verdict || '').toLowerCase();
  if (g1 && g1 !== 'proceed' && g1 !== 'pass') {
    const flag = el('span', `Inline critic: ${humanize(g1)}`, 'step-flag tone-warn');
    if (entry.gate1Verdict.reason) flag.title = entry.gate1Verdict.reason;
    flags.append(flag);
  }
  const meta = el('span', null, 'step-meta');
  const wall = toMs(entry.finishedAt) - toMs(entry.startedAt);
  const metaBits = [actorName(entry.actorId), Number.isFinite(wall) ? formatDuration(wall) : '',
    entry.usage && entry.usage.cost ? formatMoney(entry.usage.cost) : ''];
  meta.textContent = metaBits.filter(Boolean).join(' · ');
  summary.replaceChildren(no, what, flags, meta);

  const facts = el('dl', null, 'step-facts');
  const fact = (term, value) => { if (value) facts.append(el('dt', term), el('dd', value)); };
  fact('Started', formatTime(entry.startedAt));
  fact('Tool time', Number.isFinite(result.durationMs) ? formatDuration(result.durationMs) : '');
  if (entry.usage) {
    fact('Tokens', `${formatTokens(entry.usage.inputTokens)} in · ${formatTokens(entry.usage.outputTokens)} out`);
  }
  fact('Verification', verification.details);
  if (Array.isArray(verification.criteriaResults) && verification.criteriaResults.length > 0) {
    fact('Checks', verification.criteriaResults.map((c) => `${c.criterionId}: ${c.status}`).join(', '));
  }
  if (entry.gate1Verdict && entry.gate1Verdict.reason) fact('Inline critic', entry.gate1Verdict.reason);
  const blocks = [facts];
  if (action.input && Object.keys(action.input).length > 0) {
    blocks.push(el('h4', 'Input', 'step-block-title'), el('pre', stringify(action.input), 'code'));
  }
  if (result.error) blocks.push(el('h4', 'Error', 'step-block-title'), el('pre', stringify(result.error), 'code code-error'));
  if (result.output !== undefined && result.output !== null) {
    blocks.push(el('h4', 'Output', 'step-block-title'), el('pre', stringify(result.output), 'code'));
  }
  body.replaceChildren(...blocks);
}

// ---- changes (diff) ----

function splitLines(text) {
  if (text === undefined || text === null || text === '') return [];
  const lines = String(text).split(/\r?\n/);
  if (lines.length > 0 && lines[lines.length - 1] === '') lines.pop();
  return lines;
}

// Line diff via LCS on the region between the common prefix and suffix. Returns ops
// [{type:'ctx'|'add'|'del', text, oldNo?, newNo?}], or null when too large for LCS.
function lineDiff(before, after) {
  const a = splitLines(before);
  const b = splitLines(after);
  let prefix = 0;
  while (prefix < a.length && prefix < b.length && a[prefix] === b[prefix]) prefix += 1;
  let suffix = 0;
  while (suffix < a.length - prefix && suffix < b.length - prefix
    && a[a.length - 1 - suffix] === b[b.length - 1 - suffix]) suffix += 1;

  const midA = a.slice(prefix, a.length - suffix);
  const midB = b.slice(prefix, b.length - suffix);
  if (midA.length > DIFF_LCS_MAX_LINES || midB.length > DIFF_LCS_MAX_LINES) return null;

  const n = midA.length;
  const m = midB.length;
  const width = m + 1;
  const table = new Uint32Array((n + 1) * width);
  for (let i = n - 1; i >= 0; i -= 1) {
    for (let j = m - 1; j >= 0; j -= 1) {
      table[i * width + j] = midA[i] === midB[j]
        ? table[(i + 1) * width + j + 1] + 1
        : Math.max(table[(i + 1) * width + j], table[i * width + j + 1]);
    }
  }

  const ops = [];
  for (let k = 0; k < prefix; k += 1) ops.push({ type: 'ctx', text: a[k], oldNo: k + 1, newNo: k + 1 });
  let i = 0;
  let j = 0;
  while (i < n || j < m) {
    if (i < n && j < m && midA[i] === midB[j]) {
      ops.push({ type: 'ctx', text: midA[i], oldNo: prefix + i + 1, newNo: prefix + j + 1 });
      i += 1; j += 1;
    } else if (i < n && (j === m || table[(i + 1) * width + j] >= table[i * width + j + 1])) {
      ops.push({ type: 'del', text: midA[i], oldNo: prefix + i + 1 });
      i += 1;
    } else {
      ops.push({ type: 'add', text: midB[j], newNo: prefix + j + 1 });
      j += 1;
    }
  }
  for (let k = 0; k < suffix; k += 1) {
    const oldIndex = a.length - suffix + k;
    const newIndex = b.length - suffix + k;
    ops.push({ type: 'ctx', text: a[oldIndex], oldNo: oldIndex + 1, newNo: newIndex + 1 });
  }
  return ops;
}

function renderChanges(state) {
  const { diff } = state;
  const entries = diff && Array.isArray(diff.entries) ? diff.entries : [];
  let empty = '';
  if (!diff) {
    if (isActive(state.run)) empty = 'Changes appear once the agent has finished building.';
    else if (lateArtifactsPending(state).diff) empty = 'Checking for changes…';
    else empty = 'No file changes.';
  } else if (entries.length === 0) {
    empty = 'No file changes.';
  }
  setText($('changes-empty'), empty);
  setHidden($('changes-empty'), !empty);
  setHidden($('changes-truncated'), !(diff && diff.truncated));

  // The diff is computed once per diff document, not on every poll.
  if (state.renderedDiff === diff) return;
  state.renderedDiff = diff;
  $('changes').replaceChildren(...entries.map((entry, index) => diffFile(entry, index < 5)));
}

function diffFile(entry, open) {
  const details = el('details', null, 'diff-file');
  details.open = open;
  const summary = el('summary', null, 'diff-head');
  const status = String(entry.status || 'modified');
  summary.append(el('span', humanize(status), `diff-kind diff-kind-${status}`));
  summary.append(el('span', entry.path, 'diff-path'));

  const ops = lineDiff(entry.beforeContent, entry.afterContent);
  if (ops) {
    const added = ops.filter((o) => o.type === 'add').length;
    const removed = ops.filter((o) => o.type === 'del').length;
    const stats = el('span', null, 'diff-stats');
    stats.append(el('span', `+${added}`, 'diff-plus'), el('span', `−${removed}`, 'diff-minus'));
    stats.append(srOnly(` (${added} line${added === 1 ? '' : 's'} added, ${removed} removed)`));
    summary.append(stats);
  }
  details.append(summary);
  details.append(ops ? diffLines(ops) : sideBySide(entry));
  return details;
}

function diffLines(ops) {
  const block = el('div', null, 'diff-lines');
  block.setAttribute('role', 'table');
  block.setAttribute('aria-label', 'Line changes');
  if (!ops.some((op) => op.type !== 'ctx')) {
    block.append(el('div', 'No line changes (identical content or line-ending only).', 'diff-gap'));
    return block;
  }
  const keep = new Array(ops.length).fill(false);
  ops.forEach((op, i) => {
    if (op.type === 'ctx') return;
    for (let k = Math.max(0, i - DIFF_CONTEXT); k <= Math.min(ops.length - 1, i + DIFF_CONTEXT); k += 1) keep[k] = true;
  });
  let skipped = 0;
  const flush = () => {
    if (skipped > 0) block.append(el('div', `⋯ ${skipped} unchanged line${skipped === 1 ? '' : 's'}`, 'diff-gap'));
    skipped = 0;
  };
  ops.forEach((op, i) => {
    if (!keep[i]) { skipped += 1; return; }
    flush();
    const row = el('div', null, `diff-line diff-${op.type}`);
    row.setAttribute('role', 'row');
    const oldNo = el('span', op.oldNo ?? '', 'diff-no');
    const newNo = el('span', op.newNo ?? '', 'diff-no');
    const sign = el('span', op.type === 'add' ? '+' : op.type === 'del' ? '−' : ' ', 'diff-sign');
    const text = el('span', op.text, 'diff-text');
    [oldNo, newNo, sign, text].forEach((cell) => cell.setAttribute('role', 'cell'));
    if (op.type !== 'ctx') text.prepend(srOnly(op.type === 'add' ? 'added: ' : 'removed: '));
    row.append(oldNo, newNo, sign, text);
    block.append(row);
  });
  flush();
  return block;
}

function sideBySide(entry) {
  const wrap = el('div', null, 'diff-side');
  wrap.append(el('p', 'Too large for a line diff — showing both versions.', 'quiet'));
  const grid = el('div', null, 'diff-side-grid');
  const before = el('div');
  before.append(el('h4', 'Before', 'step-block-title'), el('pre', stringify(entry.beforeContent || '(empty)'), 'code'));
  const after = el('div');
  after.append(el('h4', 'After', 'step-block-title'), el('pre', stringify(entry.afterContent || '(empty)'), 'code'));
  grid.append(before, after);
  wrap.append(grid);
  return wrap;
}

// ---- verdict ----

function verdictTone(value) {
  switch (String(value || '').toLowerCase()) {
    case 'pass': case 'accepted': case 'success': case 'emit_completed': return 'ok';
    case 'fail': case 'failure': case 'error': case 'rejected': return 'bad';
    case 'concerns': case 'partial': case 'review_queue': case 'return_to_producer': case 'escalate_human': return 'warn';
    default: return 'neutral';
  }
}

function pill(text, tone) {
  return el('span', text, `pill tone-${tone || 'neutral'}`);
}

function renderVerdict(state) {
  const { acceptance, run } = state;
  const outcome = run.outcome;
  const sig = JSON.stringify([acceptance, outcome, state.contract && state.contract.criteria && state.contract.criteria.length]);
  const container = $('verdict');
  if (container.dataset.sig === sig) return;
  container.dataset.sig = sig;
  if (!acceptance && !outcome) { container.replaceChildren(); return; }

  const blocks = [];
  const head = el('div', null, 'verdict-head');
  if (isBaseline(run)) {
    // A baseline outcome carries a placeholder critic "pass": nothing was reviewed.
    head.append(el('p', 'Not reviewed (baseline)', 'verdict-title tone-neutral'));
    head.append(el('p', 'Baseline tasks run without the Critic and Grader, so there is no verdict.', 'quiet'));
  } else if (acceptance) {
    const v = VERDICTS[acceptance.verdict] || { label: humanize(acceptance.verdict), tone: verdictTone(acceptance.verdict) };
    head.append(el('p', v.label, `verdict-title tone-${v.tone}`));
    head.append(el('p', `Next: ${humanize(acceptance.nextAction)}`, 'verdict-next'));
  } else if (outcome) {
    head.append(el('p', humanize(outcome.result), `verdict-title tone-${verdictTone(outcome.result)}`));
  }
  const notes = [];
  if (outcome && acceptance && !isBaseline(run)) notes.push(`Result: ${humanize(outcome.result)}`);
  if (outcome && isBaseline(run)) notes.push(`Result: ${humanize(outcome.result)}`);
  if (outcome && outcome.escalated) notes.push('Escalated to a stronger model');
  if (outcome && outcome.failureHandling && outcome.failureHandling.stopCondition) {
    notes.push(`Ended on: ${humanize(outcome.failureHandling.stopCondition)}`);
  }
  if (notes.length) head.append(el('p', notes.join(' · '), 'verdict-notes'));
  blocks.push(head);

  if (!isBaseline(run) && acceptance && acceptance.gateL1) {
    const l1 = acceptance.gateL1;
    const card = el('section', null, 'verdict-block');
    const title = el('div', null, 'verdict-block-head');
    title.append(el('h3', 'Checks', 'verdict-block-title'), pill(humanize(l1.status), verdictTone(l1.status)));
    card.append(title, el('p', `${l1.criteriaPassed} of ${l1.criteriaTotal} passed`));
    if (Array.isArray(l1.failures) && l1.failures.length > 0) {
      const byId = new Map(((state.contract && state.contract.criteria) || []).map((c) => [c.id, c.description]));
      const list = el('ul', null, 'verdict-failures');
      l1.failures.forEach((f) => list.append(el('li', `${byId.get(f.criterionId) || f.criterionId}${f.message ? ` — ${f.message}` : ''}`)));
      card.append(list);
    }
    blocks.push(card);
  }

  if (!isBaseline(run) && acceptance && acceptance.gateL2) {
    const l2 = acceptance.gateL2;
    const card = el('section', null, 'verdict-block');
    const title = el('div', null, 'verdict-block-head');
    title.append(el('h3', 'Quality', 'verdict-block-title'), pill(humanize(l2.status), verdictTone(l2.status)));
    card.append(title);
    const score = typeof l2.score === 'number' ? l2.score.toFixed(2) : '—';
    card.append(el('p', `Score ${score}, needs ${Number(l2.threshold).toFixed(2)}${l2.holdoutApplied ? ' · hidden checks applied' : ''}`));
    if (typeof l2.score === 'number') {
      const meter = el('meter', null, 'score-meter');
      meter.min = 0; meter.max = 1; meter.value = Math.min(1, Math.max(0, l2.score));
      meter.low = Number(l2.threshold) || 0; meter.optimum = 1;
      meter.setAttribute('aria-label', `Quality score ${score} of 1`);
      card.append(meter);
    }
    if (Array.isArray(l2.judges) && l2.judges.length > 0) {
      const list = el('ul', null, 'verdict-judges');
      l2.judges.forEach((j) => list.append(el('li', `${j.judgeId}: ${Number(j.score).toFixed(2)}`)));
      card.append(list);
    }
    blocks.push(card);
  }

  if (!isBaseline(run) && outcome && (outcome.criticVerdict || outcome.criticNotes)) {
    blocks.push(noteBlock('Critic', outcome.criticVerdict, outcome.criticNotes));
  }
  if (!isBaseline(run) && outcome && (outcome.semanticGrade || outcome.semanticGradeNotes)) {
    blocks.push(noteBlock('Grader', outcome.semanticGrade, outcome.semanticGradeNotes));
  }
  container.replaceChildren(...blocks);
}

function noteBlock(title, verdict, notes) {
  const card = el('section', null, 'verdict-block');
  const head = el('div', null, 'verdict-block-head');
  head.append(el('h3', title, 'verdict-block-title'));
  if (verdict) head.append(pill(humanize(verdict), verdictTone(verdict)));
  card.append(head);
  if (notes) card.append(el('p', notes, 'verdict-text'));
  return card;
}

// ---------- recent working folders (per-browser convenience only) ----------

function readRecentDirs() {
  try {
    const parsed = JSON.parse(localStorage.getItem(RECENT_DIRS_KEY) || '[]');
    return Array.isArray(parsed) ? parsed.filter((d) => typeof d === 'string') : [];
  } catch {
    return [];
  }
}

function rememberDir(dir) {
  const dirs = [dir, ...readRecentDirs().filter((d) => d !== dir)].slice(0, RECENT_DIRS_MAX);
  try {
    localStorage.setItem(RECENT_DIRS_KEY, JSON.stringify(dirs));
  } catch {
    // Storage unavailable (private mode / quota): the suggestions are a convenience only.
  }
  renderRecentDirs();
}

function renderRecentDirs() {
  $('recent-dirs').replaceChildren(...readRecentDirs().map((dir) => {
    const option = document.createElement('option');
    option.value = dir;
    return option;
  }));
}

// ---------- dialogs ----------

let dialogReturnFocus = null;

function openDialog(dialog, focusTarget) {
  dialogReturnFocus = document.activeElement;
  if (typeof dialog.showModal === 'function') dialog.showModal();
  else dialog.setAttribute('open', '');
  if (focusTarget) focusTarget.focus();
}

function closeDialog(dialog) {
  if (dialog.open) {
    if (typeof dialog.close === 'function') dialog.close();
    else dialog.removeAttribute('open');
  }
}

function restoreFocus() {
  if (dialogReturnFocus && document.contains(dialogReturnFocus)) dialogReturnFocus.focus();
  dialogReturnFocus = null;
}

// New task: Project + Goal (+ advanced). Falls back to a folder field when the host
// has no projects API, or when the owner picks "Another folder…".
function openTaskDialog() {
  showError($('start-error'), '');
  const supported = app.projectsSupported === true;
  const projects = visibleProjects();
  const select = $('task-project');
  setHidden($('project-field'), !supported);
  if (supported) {
    const options = projects.map((p) => {
      const option = document.createElement('option');
      option.value = p.projectId;
      option.textContent = p.name;
      return option;
    });
    const other = document.createElement('option');
    other.value = OTHER_FOLDER;
    other.textContent = 'Another folder…';
    select.replaceChildren(...options, other);
    const preferred = app.scope && projects.some((p) => p.projectId === app.scope)
      ? app.scope
      : (detail && detail.run && detail.run.projectId && projects.some((p) => p.projectId === detail.run.projectId)
        ? detail.run.projectId : (projects[0] ? projects[0].projectId : OTHER_FOLDER));
    select.value = preferred;
  }
  syncTaskDialog();
  openDialog($('task-dialog'), supported && select.value !== OTHER_FOLDER ? $('goal') : (supported ? select : $('working-dir')));
}

function syncTaskDialog() {
  const supported = app.projectsSupported === true;
  const value = $('task-project').value;
  const project = supported && value !== OTHER_FOLDER ? projectById(value) : null;
  setHidden($('folder-field'), Boolean(project));
  setText($('task-project-hint'), project ? `Works in ${project.workingDir}` : '');
  setHidden($('task-project-hint'), !project);
  setText($('run-mode-default'), project
    ? `Project default (${project.defaultRunMode === 'a_prime' ? 'Baseline' : 'Governed'})`
    : 'Governed (default)');
  $('channel-id').placeholder = project && project.channelId ? project.channelId : 'approvals';
  setText($('channel-hint'), project && project.channelId
    ? `Leave empty to use the project's channel (${project.channelId}).`
    : 'The task gets its own Telegram topic with progress, questions and the result.');
}

async function onStart(event) {
  event.preventDefault();
  const supported = app.projectsSupported === true;
  const projectValue = $('task-project').value;
  const useProject = supported && projectValue && projectValue !== OTHER_FOLDER;
  const goal = $('goal').value.trim();
  const workingDir = $('working-dir').value.trim();
  if (!goal) { showError($('start-error'), 'Describe the goal.'); $('goal').focus(); return; }
  if (!useProject && !workingDir) { showError($('start-error'), 'Choose the working folder.'); $('working-dir').focus(); return; }

  const request = { goal };
  if (useProject) request.projectId = projectValue;
  else request.workingDir = workingDir;
  const mode = $('run-mode').value;
  if (mode) request.runMode = mode;
  else if (!useProject) request.runMode = 'governed';
  const channelId = $('channel-id').value.trim();
  if (channelId) request.channelId = channelId;

  $('start-button').disabled = true;
  try {
    const { data: accepted } = await api('/api/runs', { method: 'POST', body: JSON.stringify(request) });
    showError($('start-error'), '');
    if (!useProject) rememberDir(workingDir);
    $('goal').value = '';
    $('channel-id').value = '';
    $('run-mode').value = '';
    closeDialog($('task-dialog'));
    dialogReturnFocus = null;
    await refreshList();
    if (accepted && accepted.runId) navigate({ project: useProject ? projectValue : app.scope, task: accepted.runId });
  } catch (err) {
    showError($('start-error'), `Could not start the task: ${err.message}`);
  } finally {
    $('start-button').disabled = false;
  }
}

function openProjectDialog() {
  ['project-error', 'project-name-error', 'project-folder-error'].forEach((id) => showError($(id), ''));
  setAttr($('project-name'), 'aria-invalid', null);
  setAttr($('project-folder'), 'aria-invalid', null);
  openDialog($('project-dialog'), $('project-name'));
}

const FOLDER_CODES = new Set(['ERRRUN004', 'ERRRUN002']);
const NAME_CODES = new Set(['ERRPRJ409']);

async function onCreateProject(event) {
  event.preventDefault();
  ['project-error', 'project-name-error', 'project-folder-error'].forEach((id) => showError($(id), ''));
  setAttr($('project-name'), 'aria-invalid', null);
  setAttr($('project-folder'), 'aria-invalid', null);
  const name = $('project-name').value.trim();
  const workingDir = $('project-folder').value.trim();
  let invalid = false;
  if (!name) { showError($('project-name-error'), 'Give the project a name.'); setAttr($('project-name'), 'aria-invalid', 'true'); invalid = true; }
  if (!workingDir) { showError($('project-folder-error'), 'Choose the project folder.'); setAttr($('project-folder'), 'aria-invalid', 'true'); invalid = true; }
  if (invalid) { (name ? $('project-folder') : $('project-name')).focus(); return; }

  const request = { name, workingDir, defaultRunMode: $('project-mode').value };
  const channelId = $('project-channel').value.trim();
  if (channelId) request.channelId = channelId;

  $('project-button').disabled = true;
  try {
    const { data } = await api('/api/projects', { method: 'POST', body: JSON.stringify(request) });
    ['project-name', 'project-folder', 'project-channel'].forEach((id) => { $(id).value = ''; });
    $('project-mode').value = 'governed';
    closeDialog($('project-dialog'));
    dialogReturnFocus = null;
    app.projectsCheckedAt = 0;
    await refreshProjects();
    renderAll();
    if (data && data.projectId) navigate({ project: data.projectId });
  } catch (err) {
    if (FOLDER_CODES.has(err.code)) {
      showError($('project-folder-error'), err.message);
      setAttr($('project-folder'), 'aria-invalid', 'true');
      $('project-folder').focus();
    } else if (NAME_CODES.has(err.code) || err.status === 409) {
      showError($('project-name-error'), err.message);
      setAttr($('project-name'), 'aria-invalid', 'true');
      $('project-name').focus();
    } else {
      showError($('project-error'), `Could not create the project: ${err.message}`);
    }
  } finally {
    $('project-button').disabled = false;
  }
}

// ---------- task actions ----------

function setCancelConfirm(open) {
  setHidden($('cancel-confirm'), !open);
  const cancellable = detail && isActive(detail.run) && !app.cancelRequested.has(detail.runId);
  setHidden($('cancel-button'), open || !cancellable);
}

async function onCancelConfirmed() {
  const id = app.taskId;
  if (!id) return;
  $('cancel-yes').disabled = true;
  try {
    await api(runPath(id, '/cancel'), { method: 'POST' });
    app.cancelRequested.add(id);
    showError($('detail-error'), '');
    setCancelConfirm(false);
    if (detail && detail.runId === id && detail.run) renderSummary(detail);
    if (detail && detail.runId === id) scheduleDetail(0);
  } catch (err) {
    showError($('detail-error'), `Could not cancel the task: ${err.message}`);
  } finally {
    $('cancel-yes').disabled = false;
  }
}

async function onAnswer(event) {
  event.preventDefault();
  const id = app.taskId;
  const answer = $('answer').value.trim();
  if (!id || !answer) {
    showError($('answer-error'), 'Type an answer first.');
    return;
  }
  $('answer-button').disabled = true;
  try {
    await api(runPath(id, '/answer'), { method: 'POST', body: JSON.stringify({ answer }) });
    $('answer').value = '';
    showError($('answer-error'), '');
    if (detail && detail.runId === id && detail.run) {
      // Optimistically clear the question; the next poll is authoritative.
      detail.run = { ...detail.run, pendingQuestion: null };
      replaceRunInList(detail.run);
      const listed = app.runs.find((r) => r.runId === id);
      if (listed) delete listed.pendingQuestion;
      renderDetail(detail);
      renderTitles();
      scheduleDetail(0);
    }
  } catch (err) {
    showError($('answer-error'), `Could not send the answer: ${err.message}`);
  } finally {
    $('answer-button').disabled = false;
  }
}

async function onCopyId() {
  const id = app.taskId;
  if (!id) return;
  const button = $('copy-id');
  try {
    await navigator.clipboard.writeText(id);
    button.textContent = 'Copied';
  } catch {
    button.textContent = 'Copy failed';
  }
  setTimeout(() => { button.textContent = 'Copy ID'; }, 1500);
}

// ---------- responsive drawer ----------

function setDrawer(open) {
  const shell = $('app-shell');
  shell.classList.toggle('drawer-open', open);
  $('drawer-button').setAttribute('aria-expanded', String(open));
  setHidden($('scrim'), !open);
  syncDrawerInert();
  if (open) {
    const target = $('sidebar').querySelector('[aria-current="page"]') || $('sidebar').querySelector('a, button');
    if (target) target.focus();
  }
}

function syncDrawerInert() {
  const closedDrawer = narrowLayout.matches && !$('app-shell').classList.contains('drawer-open');
  $('sidebar').inert = closedDrawer;
  $('main').inert = narrowLayout.matches && !closedDrawer;
}

// ---------- wiring ----------

$('start-form').addEventListener('submit', onStart);
$('project-form').addEventListener('submit', onCreateProject);
$('answer-form').addEventListener('submit', onAnswer);
$('task-project').addEventListener('change', syncTaskDialog);
$('new-task-button').addEventListener('click', openTaskDialog);
$('now-new-task').addEventListener('click', openTaskDialog);
$('new-project-button').addEventListener('click', openProjectDialog);
$('start-cancel').addEventListener('click', () => closeDialog($('task-dialog')));
$('project-cancel').addEventListener('click', () => closeDialog($('project-dialog')));
$('task-dialog').addEventListener('close', restoreFocus);
$('project-dialog').addEventListener('close', restoreFocus);
$('cancel-button').addEventListener('click', () => { setCancelConfirm(true); $('cancel-no').focus(); });
$('cancel-no').addEventListener('click', () => { setCancelConfirm(false); $('cancel-button').focus(); });
$('cancel-yes').addEventListener('click', onCancelConfirmed);
$('copy-id').addEventListener('click', onCopyId);
$('more-button').addEventListener('click', () => { app.recentLimit += RECENT_PAGE; renderTaskList(); });
$('tablist').addEventListener('click', (event) => {
  const tab = event.target.closest('[role="tab"]');
  if (tab) selectTab(tab.dataset.tab);
});
$('tablist').addEventListener('keydown', onTabKey);
$('drawer-button').addEventListener('click', () => setDrawer(!$('app-shell').classList.contains('drawer-open')));
$('scrim').addEventListener('click', () => { setDrawer(false); $('drawer-button').focus(); });
document.addEventListener('keydown', (event) => {
  if (event.key === 'Escape' && $('app-shell').classList.contains('drawer-open')) {
    setDrawer(false);
    $('drawer-button').focus();
  }
});
narrowLayout.addEventListener('change', () => setDrawer(false));
window.addEventListener('hashchange', applyRoute);
document.addEventListener('visibilitychange', () => {
  if (document.hidden) return;
  refreshList();
  if (detail && !detail.done && !detailTimer && !detail.busy) scheduleDetail(0);
});

renderRecentDirs();
syncDrawerInert();
applyRoute();
refreshList();
scheduleList();
