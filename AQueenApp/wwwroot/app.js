// AQueen run dashboard (AB#814; v1 was AB#805). Plain ES module, no build step.
// Every piece of server-supplied text is rendered through textContent / DOM APIs —
// never parsed as HTML (a WebUiSmokeTests check guards this).

const LIST_POLL_MS = 3000;
const DETAIL_POLL_MS = 2000;
const TERMINAL_ARTIFACT_ATTEMPTS = 5;
const RECENT_DIRS_KEY = 'aqueen.recentDirs';
const RECENT_DIRS_MAX = 10;
const ACTIVE = new Set(['pending', 'running']);
const TERMINAL_PHASES = new Set(['finished', 'stopped', 'failed']);
const DIFF_LCS_MAX_LINES = 2000;
const DIFF_CONTEXT = 3;
const OUTPUT_MAX_CHARS = 20000;

const GOVERNED_STAGES = [
  { phase: 'planning', label: 'Planning' },
  { phase: 'recall', label: 'Recall', optional: true },
  { phase: 'acting', label: 'Acting', sub: 'Ant' },
  { phase: 'reference_tests', label: 'Reference tests' },
  { phase: 'domain_checks', label: 'Domain checks' },
  { phase: 'diff', label: 'Diff' },
  { phase: 'critic', label: 'Critic' },
  { phase: 'grading', label: 'Grading', sub: 'Grader' },
  { phase: 'healing', label: 'Healing', optional: true },
  { phase: 'memory', label: 'Memory' },
  { phase: 'done', label: 'Done' },
];

const APRIME_STAGES = [
  { phase: 'planning', label: 'Planning' },
  { phase: 'acting', label: 'Acting', sub: 'Baseline ant' },
  { phase: 'diff', label: 'Diff' },
  { phase: 'done', label: 'Done' },
];

const ACTORS = {
  'ide-ant': { name: 'Ant', role: 'Edits & runs tools' },
  gate1: { name: 'Inline critic', role: 'Checks each risky step before it runs' },
  critic: { name: 'Critic', role: 'Judges the result' },
  'semantic-grader': { name: 'Grader', role: 'Grades the quality of the change' },
  'baseline-ant': { name: 'Baseline ant', role: 'Ungoverned baseline agent' },
};

const ACTION_LABELS = {
  read_file: 'Read file',
  edit_file: 'Edit file',
  replace_in_file: 'Replace in file',
  list_files: 'List files',
  run_tests: 'Run tests',
  ask_owner: 'Ask owner',
};

const CHECK_KINDS = {
  exitCode: 'Exit code',
  fileUnchanged: 'File unchanged',
  referenceTests: 'Reference tests',
  domainCheck: 'Domain check',
};

const STATE_TEXT = {
  done: 'done',
  active: 'in progress',
  pending: 'not started',
  skipped: 'skipped',
  'not-run': 'not run',
  failed: 'failed',
  stopped: 'stopped',
  unknown: 'not recorded',
};

const $ = (id) => document.getElementById(id);
const narrowLayout = window.matchMedia('(max-width: 900px)');

// ---------- small DOM + formatting helpers ----------

function el(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined && text !== null && text !== '') node.textContent = String(text);
  if (className) node.className = className;
  return node;
}

function srOnly(text) {
  return el('span', text, 'sr-only');
}

function showError(node, message) {
  node.textContent = message || '';
  node.hidden = !message;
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
  const sameDay = date.toDateString() === new Date().toDateString();
  return sameDay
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

function formatAgo(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return '';
  const delta = Date.now() - ms;
  if (delta < 5000) return 'just now';
  if (delta < 24 * 3600 * 1000) return `${formatDuration(delta)} ago`;
  return formatTime(value);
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
      style: 'currency', currency, minimumFractionDigits: 2, maximumFractionDigits: 4,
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

function isActive(run) {
  return Boolean(run) && ACTIVE.has(run.status);
}

function awaitingInput(run) {
  return Boolean(run) && run.status === 'running' && Boolean(run.pendingQuestion);
}

// A stopped run carries a reason in `error`; the bare default reason adds nothing.
function runProblem(run) {
  if (!run || !run.error) return null;
  if (run.status === 'failed') return { tone: 'bad', text: `Error: ${run.error}` };
  if (run.status === 'stopped' && run.error.trim().toLowerCase() === 'stopped') return null;
  return { tone: 'warn', text: `${run.status === 'stopped' ? 'Stop reason' : 'Note'}: ${run.error}` };
}

const FINAL_AFTER_MS = 30000;

function runElapsedMs(run) {
  const start = toMs(run.createdAt);
  const end = run.completedAt ? toMs(run.completedAt) : Date.now();
  return end - start;
}

// ---------- chips ----------

function statusChip(run) {
  const key = awaitingInput(run) ? 'awaiting-input' : run.status;
  const label = awaitingInput(run) ? 'Awaiting input' : humanize(run.status);
  return chip(label, `status-${key}`, { live: isActive(run) });
}

function chip(label, variant, { live = false, title } = {}) {
  const node = el('span', null, `chip ${variant || 'chip-neutral'}`);
  node.append(el('span', null, 'chip-icon'));
  if (live) node.classList.add('is-live');
  node.append(el('span', label, 'chip-label'));
  if (title) node.title = title;
  return node;
}

// pass / fail / concerns / ... → chip variant
function verdictVariant(value) {
  switch (String(value || '').toLowerCase()) {
    case 'pass':
    case 'ok':
    case 'success':
    case 'accepted':
    case 'proceed':
    case 'emit_completed':
    case 'succeeded':
      return 'tone-ok';
    case 'fail':
    case 'failure':
    case 'error':
    case 'rejected':
    case 'failed':
      return 'tone-bad';
    case 'concerns':
    case 'partial':
    case 'flag':
    case 'review_queue':
    case 'stopped':
    case 'return_to_producer':
    case 'escalate_human':
      return 'tone-warn';
    default:
      return 'tone-neutral';
  }
}

function verdictChip(value) {
  return chip(humanize(value), verdictVariant(value));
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

// ---------- recent working dirs (per-browser convenience only) ----------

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
    // Storage unavailable (private mode / quota): the datalist is a convenience only.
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

// ---------- run list ----------

let selectedRunId = null;
let lastRuns = [];
let listLoaded = false;

async function refreshList() {
  if (document.hidden) return;
  try {
    const { data } = await getOnce('/api/runs');
    showError($('list-error'), '');
    lastRuns = Array.isArray(data) ? data : [];
    listLoaded = true;
    renderList(lastRuns);
  } catch (err) {
    showError($('list-error'), `Could not load runs: ${err.message}`);
  }
}

function renderList(runs) {
  if (!listLoaded) return;
  const list = $('run-list');
  const focusedId = document.activeElement && document.activeElement.dataset
    ? document.activeElement.dataset.runId : undefined;

  if (runs.length === 0) {
    list.replaceChildren(el('li', 'No runs yet — start one with “New run”.', 'muted empty-row'));
    return;
  }

  const sorted = [...runs].sort((a, b) => toMs(b.createdAt) - toMs(a.createdAt));
  list.replaceChildren(...sorted.map((run) => {
    const item = el('li');
    const button = el('button', null, 'run-item');
    button.type = 'button';
    button.dataset.runId = run.runId;
    if (run.runId === selectedRunId) {
      button.classList.add('selected');
      button.setAttribute('aria-current', 'true');
    }
    button.addEventListener('click', () => {
      selectViaHash(run.runId);
      if (narrowLayout.matches) $('detail').focus();
    });

    const top = el('div', null, 'run-top');
    const left = el('span', null, 'run-top-left');
    left.append(statusChip(run), modeBadge(run.mode));
    const elapsed = formatDuration(runElapsedMs(run));
    const time = el('span', null, 'run-when muted');
    time.append(el('span', formatShortTime(run.createdAt)));
    if (elapsed) time.append(el('span', ` · ${isActive(run) ? 'running ' : ''}${elapsed}`));
    time.title = formatTime(run.createdAt);
    top.append(left, time);

    button.append(top, el('span', snippet(run.goal) || '(no goal)', 'run-goal'));
    const problem = runProblem(run);
    const result = problem ? problem.text : (run.outcome && run.outcome.result && run.status !== 'succeeded'
      ? `Result: ${humanize(run.outcome.result)}` : '');
    if (result) button.append(el('span', snippet(result, 110), 'run-sub muted'));
    item.append(button);
    return item;
  }));

  if (focusedId) {
    const again = list.querySelector(`[data-run-id="${CSS.escape(focusedId)}"]`);
    if (again) again.focus();
  }
}

function modeBadge(mode) {
  const label = mode === 'a_prime' ? 'A-prime' : humanize(mode || 'governed');
  return el('span', label, `mode-badge mode-${mode || 'governed'}`);
}

// ---------- detail state + polling ----------

let detail = null;
let detailTimer = null;
let detailBusy = false;
let generation = 0;
const openSteps = new Set();
let renderedLedgerKey = '';
let renderedDiff = null;
let lastStatusLabel = '';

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
    acceptanceTries: 0,
    diffTries: 0,
    terminalTicks: 0,
    done: false,
  };
}

function stopDetailPolling() {
  if (detailTimer) clearTimeout(detailTimer);
  detailTimer = null;
  detailBusy = false;
  generation += 1;
}

function scheduleDetail(delay = DETAIL_POLL_MS) {
  if (detailTimer) clearTimeout(detailTimer);
  const gen = generation;
  detailTimer = setTimeout(() => pollDetail(gen), delay);
}

async function pollDetail(gen) {
  detailTimer = null;
  if (gen !== generation || !detail || detailBusy) return;
  if (document.hidden) return; // resumed by visibilitychange
  detailBusy = true;
  try {
    await pollDetailOnce(gen);
  } finally {
    if (gen === generation) detailBusy = false;
  }
}

async function pollDetailOnce(gen) {

  const state = detail;
  const id = encodeURIComponent(state.runId);
  const base = `/api/runs/${id}`;
  const terminalBefore = state.run && !isActive(state.run);

  const wants = {
    run: getOnce(base),
    progress: getOnce(`${base}/progress`),
    ledger: getOnce(`${base}/ledger`),
    agents: getOnce(`${base}/agents`),
  };
  if (!state.contract) wants.contract = getOnce(`${base}/contract`);
  if (!state.run) {
    // First look: most selected runs are finished, so ask for the late artifacts now
    // rather than one poll later (a 204 here costs nothing and is not counted).
    wants.acceptance = getOnce(`${base}/acceptance`);
    wants.diff = getOnce(`${base}/diff`);
  } else if (terminalBefore) {
    if (!state.acceptance && state.run.mode !== 'a_prime' && state.acceptanceTries < TERMINAL_ARTIFACT_ATTEMPTS) {
      wants.acceptance = getOnce(`${base}/acceptance`);
      state.acceptanceTries += 1;
    }
    if (!state.diff && state.diffTries < TERMINAL_ARTIFACT_ATTEMPTS) {
      wants.diff = getOnce(`${base}/diff`);
      state.diffTries += 1;
    }
  }

  const keys = Object.keys(wants);
  const settled = await Promise.allSettled(keys.map((k) => wants[k]));
  if (gen !== generation) return;

  const firstLook = !state.run;
  let failure = null;
  keys.forEach((key, i) => {
    const result = settled[i];
    if (result.status === 'fulfilled') {
      const value = result.value.data;
      if (key === 'ledger') state.ledger = Array.isArray(value) ? value : [];
      else if (value !== null || key === 'progress') state[key] = value;
    } else if (!failure) {
      failure = { key, error: result.reason };
    }
  });

  if (failure && failure.key === 'run') {
    showError($('detail-error'), failure.error.status === 404
      ? 'This run does not exist on this host.'
      : `Could not load run: ${failure.error.message}`);
    if (failure.error.status === 404) { $('detail-body').hidden = true; return; }
  } else if (failure) {
    showError($('detail-error'), `Could not load ${failure.key}: ${failure.error.message}`);
  } else {
    showError($('detail-error'), '');
  }

  // A run that finished well before we first looked has written everything it ever
  // will: a 204 for acceptance / diff is final, so skip the just-finished retries.
  if (firstLook && state.run && !isActive(state.run)
    && Date.now() - toMs(state.run.completedAt) > FINAL_AFTER_MS) {
    state.acceptanceTries = TERMINAL_ARTIFACT_ATTEMPTS;
    state.diffTries = TERMINAL_ARTIFACT_ATTEMPTS;
    state.terminalTicks = 1;
  }

  if (state.run) renderDetail(state);

  // Keep polling while live; once terminal, one more full refresh, then only the
  // late artifacts (acceptance / diff) until they arrive or the retries run out.
  if (state.run && !isActive(state.run)) {
    state.terminalTicks += 1;
    const acceptancePending = !state.acceptance && state.run.mode !== 'a_prime'
      && state.acceptanceTries < TERMINAL_ARTIFACT_ATTEMPTS;
    const diffPending = !state.diff && state.diffTries < TERMINAL_ARTIFACT_ATTEMPTS;
    if (state.terminalTicks >= 2 && !acceptancePending && !diffPending) {
      state.done = true;
      return;
    }
  }
  scheduleDetail();
}

function selectRun(runId) {
  stopDetailPolling();
  selectedRunId = runId;
  openSteps.clear();
  renderedLedgerKey = '';
  renderedDiff = null;
  lastStatusLabel = '';
  showError($('answer-error'), '');
  showError($('detail-error'), '');
  $('answer').value = '';
  $('detail-empty').hidden = Boolean(runId);
  $('detail-body').hidden = true;
  detail = runId ? newDetailState(runId) : null;
  if (runId) pollDetail(generation);
  renderList(lastRuns);
}

function runIdFromHash() {
  const hash = location.hash || '';
  let match = /^#run=(.+)$/.exec(hash);
  if (!match) match = /^#\/runs\/(.+)$/.exec(hash); // v1 links
  if (!match) return null;
  try { return decodeURIComponent(match[1]); } catch { return null; }
}

function selectViaHash(runId) {
  const target = `#run=${encodeURIComponent(runId)}`;
  if (location.hash === target) selectRun(runId);
  else location.hash = target;
}

// ---------- detail rendering ----------

function renderDetail(state) {
  const { run } = state;
  $('detail-body').hidden = false;
  renderHeader(state);
  renderQuestion(run);
  renderPipeline(state);
  renderAgents(state);
  renderTasks(state);
  renderBudgets(state);
  renderVerdict(state);
  renderTimeline(state);
  renderChanges(state);
}

function renderHeader(state) {
  const { run, contract } = state;
  $('detail-run-id').textContent = `Run ${run.runId}`;
  $('detail-title').textContent = run.goal || '(no goal)';

  const statusLabel = awaitingInput(run) ? 'awaiting input' : run.status;
  if (statusLabel !== lastStatusLabel) {
    $('detail-status').replaceChildren(statusChip(run));
    lastStatusLabel = statusLabel;
  }
  $('detail-mode').replaceChildren(modeBadge(run.mode));

  const parts = [`Created ${formatTime(run.createdAt)}`];
  if (run.completedAt) parts.push(`completed ${formatTime(run.completedAt)}`);
  const elapsed = formatDuration(runElapsedMs(run));
  const timeoutMs = contract ? parseIsoDuration(contract.timeout) : NaN;
  if (elapsed) {
    parts.push(Number.isFinite(timeoutMs)
      ? `${isActive(run) ? 'elapsed' : 'took'} ${elapsed} of ${formatDuration(timeoutMs)} timeout`
      : `${isActive(run) ? 'elapsed' : 'took'} ${elapsed}`);
  }
  $('detail-times').textContent = parts.join(' · ');
  $('detail-workdir').textContent = run.workingDir || '';
  $('detail-workdir').title = 'Working directory';

  $('cancel-button').hidden = !isActive(run);

  const runError = $('run-error');
  const problem = runProblem(run);
  runError.textContent = problem ? problem.text : '';
  runError.className = `run-error pre tone-${problem ? problem.tone : 'bad'}`;
  runError.hidden = !problem;
}

function renderQuestion(run) {
  const hasQuestion = awaitingInput(run);
  const panel = $('question-panel');
  const wasHidden = panel.hidden;
  panel.hidden = !hasQuestion;
  $('question-text').textContent = hasQuestion ? run.pendingQuestion : '';
  if (hasQuestion && wasHidden) document.title = 'Input needed · AQueen runs';
  if (!hasQuestion && !wasHidden) document.title = 'AQueen runs';
}

// ---- pipeline ----

function phaseMarks(progress) {
  const history = progress && Array.isArray(progress.history) ? progress.history : [];
  return history.filter((m) => m && typeof m.phase === 'string');
}

// The pipeline lane. Terminal authority is the RUN STATUS, not progress.json —
// progress can be stale (e.g. a refused resume leaves the last pre-crash stage).
function computePipeline(state) {
  const { run, progress } = state;
  const marks = phaseMarks(progress);
  const stageDefs = run.mode === 'a_prime' ? APRIME_STAGES : GOVERNED_STAGES;
  const seen = new Map();
  marks.forEach((mark, index) => {
    if (!TERMINAL_PHASES.has(mark.phase)) seen.set(mark.phase, index);
  });
  const stages = stageDefs.filter((s) => !s.optional || seen.has(s.phase));
  const finishedMark = marks.find((m) => m.phase === 'finished');
  const active = isActive(run);

  // Index (into `stages`) of the furthest stage the run reached.
  let reached = -1;
  stages.forEach((stage, i) => { if (seen.has(stage.phase)) reached = i; });
  if (reached === -1 && run.status === 'running') reached = 0; // no progress yet: planning

  const endOf = (phase) => {
    const index = seen.get(phase);
    if (index === undefined) return NaN;
    const next = marks[index + 1];
    if (next) return toMs(next.startedAt);
    if (!active && run.completedAt) return toMs(run.completedAt);
    return active ? Date.now() : NaN;
  };

  const doneIndex = stages.length - 1;
  return stages.map((stage, i) => {
    const mark = seen.has(stage.phase) ? marks[seen.get(stage.phase)] : null;
    const start = mark ? toMs(mark.startedAt) : NaN;
    let duration = mark ? endOf(stage.phase) - start : NaN;
    let state;

    if (i === doneIndex) {
      // The end node always reports the run's own terminal status.
      if (active) state = 'pending';
      else if (run.status === 'succeeded') state = 'done';
      else state = run.status === 'failed' ? 'failed' : 'stopped';
      return { ...stage, state, duration: NaN, at: run.completedAt || (finishedMark && finishedMark.startedAt) };
    }

    if (run.status === 'pending') {
      state = 'pending';
    } else if (active) {
      if (i < reached) state = mark ? 'done' : 'skipped';
      else if (i === reached) state = 'active';
      else state = 'pending';
      if (i === reached && !mark) duration = runElapsedMs(run);
    } else if (reached === -1) {
      // Terminal with no stage history (predates AB#812, or stopped before planning).
      state = run.status === 'succeeded' ? 'unknown' : 'not-run';
      if (i === 0 && run.status !== 'succeeded') state = run.status === 'failed' ? 'failed' : 'stopped';
    } else if (i < reached) {
      state = mark ? 'done' : 'skipped';
    } else if (i === reached) {
      if (finishedMark || run.status === 'succeeded') state = 'done';
      else state = run.status === 'failed' ? 'failed' : 'stopped';
    } else {
      state = finishedMark || run.status === 'succeeded' ? 'skipped' : 'not-run';
    }
    return { ...stage, state, duration, at: mark ? mark.startedAt : null };
  });
}

function activePhase(state) {
  if (!isActive(state.run) || awaitingInput(state.run)) return null;
  const stages = computePipeline(state);
  const current = stages.find((s) => s.state === 'active');
  return current ? current.phase : null;
}

function renderPipeline(state) {
  const stages = computePipeline(state);
  const list = $('pipeline');
  list.replaceChildren(...stages.map((stage, i) => {
    const item = el('li', null, `stage state-${stage.state}`);
    if (stage.state === 'active') item.setAttribute('aria-current', 'step');
    const dot = el('span', null, 'stage-dot');
    dot.setAttribute('aria-hidden', 'true');
    const label = el('span', null, 'stage-label');
    label.append(el('span', stage.label), srOnly(`: ${STATE_TEXT[stage.state]}`));
    item.append(dot, label);
    if (stage.sub) item.append(el('span', stage.sub, 'stage-sub'));
    const meta = stageMeta(stage, state.run);
    item.append(el('span', meta, 'stage-meta'));
    if (stage.at) item.title = `${stage.label} started ${formatTime(stage.at)}`;
    if (i < stages.length - 1) item.dataset.next = stages[i + 1].state;
    return item;
  }));

  const note = $('pipeline-note');
  let text = '';
  if (!state.progress && !isActive(state.run)) {
    text = 'No stage history was recorded for this run (it predates stage tracking, or stopped before planning finished).';
  } else if (!state.progress && state.run.status === 'pending') {
    text = 'Queued — waiting for the runner to pick it up.';
  } else if (awaitingInput(state.run)) {
    text = 'Paused: the agent asked you a question (see above).';
  }
  note.textContent = text;
  note.hidden = !text;
}

function stageMeta(stage, run) {
  if (stage.state === 'active') {
    const d = formatDuration(stage.duration);
    return d ? `${d} so far` : 'working…';
  }
  if (stage.state === 'done' && Number.isFinite(stage.duration)) return formatDuration(stage.duration);
  if (stage.phase === 'done' && stage.state !== 'pending') return humanize(run.status);
  return STATE_TEXT[stage.state];
}

// ---- agents ----

function activeActor(state) {
  const phase = activePhase(state);
  if (phase === 'acting') return state.run.mode === 'a_prime' ? 'baseline-ant' : 'ide-ant';
  if (phase === 'critic') return 'critic';
  if (phase === 'grading') return 'semantic-grader';
  return null;
}

function renderAgents(state) {
  const container = $('agents');
  const agents = state.agents && Array.isArray(state.agents.agents) ? [...state.agents.agents] : [];
  const current = activeActor(state);
  if (current && !agents.some((a) => a.actorId === current)) {
    agents.push({ actorId: current, placeholder: true });
  }

  if (agents.length === 0) {
    container.replaceChildren(el('p', isActive(state.run)
      ? 'No model calls yet.'
      : 'No model calls were recorded for this run.', 'muted'));
  } else {
    container.replaceChildren(...agents.map((agent) => agentCard(agent, agent.actorId === current)));
  }

  const totals = state.agents && state.agents.totals;
  const totalsNode = $('agents-totals');
  if (totals && totals.calls > 0) {
    totalsNode.textContent = `${integerFormat.format(totals.calls)} attempts · `
      + `${formatTokens(totals.inputTokens + totals.cacheReadTokens + totals.cacheCreationTokens)} in / `
      + `${formatTokens(totals.outputTokens)} out tokens · ${formatMoney(totals.cost)}`;
  } else {
    totalsNode.textContent = '';
  }
}

function agentCard(agent, isCurrent) {
  const known = ACTORS[agent.actorId] || { name: agent.actorId, role: 'Agent' };
  const card = el('article', null, 'agent-card');
  if (isCurrent) card.classList.add('is-active');

  const head = el('header', null, 'agent-head');
  const titleWrap = el('div');
  titleWrap.append(el('h4', known.name, 'agent-name'), el('p', known.role, 'agent-role muted'));
  head.append(titleWrap);
  if (isCurrent) head.append(chip('Active now', 'tone-accent', { live: true }));
  card.append(head);

  if (agent.placeholder) {
    card.append(el('p', 'Working — no completed model call recorded yet.', 'muted agent-wait'));
    card.append(el('p', agent.actorId, 'mono muted agent-id'));
    return card;
  }

  const stats = el('dl', null, 'agent-stats');
  const add = (term, value, title) => {
    const dt = el('dt', term);
    const dd = el('dd', value);
    if (title) dd.title = title;
    stats.append(dt, dd);
  };
  add('Attempts', integerFormat.format(agent.calls), 'Model-gateway attempts, including retries');
  add('Tokens in', formatTokens(agent.inputTokens), `${integerFormat.format(agent.inputTokens)} uncached input tokens`);
  add('Tokens out', formatTokens(agent.outputTokens), integerFormat.format(agent.outputTokens));
  add('Cache r / w', `${formatTokens(agent.cacheReadTokens)} / ${formatTokens(agent.cacheCreationTokens)}`,
    `${integerFormat.format(agent.cacheReadTokens)} cache-read, ${integerFormat.format(agent.cacheCreationTokens)} cache-write tokens`);
  add('Cost', formatMoney(agent.cost));
  add('Model time', formatDuration(agent.totalDurationMs));
  add('Last active', formatAgo(agent.lastCallAt), formatTime(agent.lastCallAt));
  if (agent.lastStepNumber > 0) add('Last step', `#${agent.lastStepNumber}`);
  card.append(stats);
  card.append(el('p', agent.actorId, 'mono muted agent-id'));
  return card;
}

// ---- tasks (success criteria) ----

function criterionStatuses(state) {
  const statuses = new Map();
  const outcome = state.run.outcome;
  if (outcome && Array.isArray(outcome.successCriteria) && outcome.successCriteria.length > 0) {
    outcome.successCriteria.forEach((c) => statuses.set(c.criterionId, { status: c.status, source: 'final' }));
    return statuses;
  }
  for (let i = state.ledger.length - 1; i >= 0; i -= 1) {
    const verification = state.ledger[i].verificationResult;
    const results = verification && Array.isArray(verification.criteriaResults) ? verification.criteriaResults : [];
    if (results.length > 0) {
      results.forEach((c) => statuses.set(c.criterionId, { status: c.status, source: `step ${state.ledger[i].stepNumber}` }));
      break;
    }
  }
  return statuses;
}

function renderTasks(state) {
  const list = $('tasks');
  const count = $('tasks-count');
  const criteria = state.contract && Array.isArray(state.contract.criteria) ? state.contract.criteria : [];
  if (criteria.length === 0) {
    count.textContent = '';
    list.replaceChildren(el('li', state.contract
      ? 'The contract has no success criteria.'
      : 'Tasks appear once the contract is sealed.', 'muted empty-row'));
    return;
  }

  const statuses = criterionStatuses(state);
  let done = 0;
  list.replaceChildren(...criteria.map((criterion) => {
    const found = statuses.get(criterion.id);
    const status = found ? String(found.status).toLowerCase() : 'pending';
    if (status === 'pass') done += 1;
    const item = el('li', null, `task task-${status === 'pass' ? 'done' : status === 'fail' ? 'failed' : 'pending'}`);
    const mark = el('span', null, 'task-mark');
    mark.setAttribute('aria-hidden', 'true');
    const body = el('div', null, 'task-body');
    const title = el('p', null, 'task-title');
    title.append(el('span', criterion.description || criterion.id));
    body.append(title);

    const meta = el('p', null, 'task-meta');
    meta.append(el('span', status === 'pass' ? 'Done' : status === 'fail' ? 'Failed' : 'Pending', `task-state ${verdictVariant(status)}`));
    meta.append(el('span', CHECK_KINDS[criterion.checkKind] || criterion.checkKind || 'check', 'tag'));
    if (criterion.holdout) {
      const tag = el('span', 'holdout', 'tag tag-holdout');
      tag.title = 'Withheld from the agent; evaluated only by the Critic.';
      meta.append(tag);
    }
    if (found && found.source !== 'final') meta.append(el('span', `as of ${found.source}`, 'muted'));
    meta.append(el('span', criterion.id, 'mono muted'));
    body.append(meta);
    item.append(mark, body);
    return item;
  }));
  count.textContent = `${done} of ${criteria.length} done`;
}

// ---- budgets ----

function renderBudgets(state) {
  const container = $('budgets');
  const { contract, run } = state;
  if (!contract) {
    container.replaceChildren(el('p', 'Budgets appear once the contract is sealed.', 'muted'));
    return;
  }

  const outcomeSteps = run.outcome ? Number(run.outcome.totalSteps) || 0 : 0;
  const steps = Math.max(state.ledger.length, outcomeSteps);
  const spent = state.agents && state.agents.totals ? moneyAmount(state.agents.totals.cost) : NaN;
  const costCap = moneyAmount(contract.costBudget);
  const timeoutMs = parseIsoDuration(contract.timeout);
  const elapsedMs = runElapsedMs(run);

  container.replaceChildren(
    budgetBar('Steps', steps, contract.maxSteps,
      `${steps} of ${contract.maxSteps}`,
      run.mode === 'a_prime' && state.ledger.length === 0 ? 'A-prime runs keep no step ledger.' : ''),
    budgetBar('Cost', Number.isNaN(spent) ? 0 : spent, costCap,
      `${formatMoney(state.agents && state.agents.totals ? state.agents.totals.cost : { amount: 0, currency: contract.costBudget.currency })} of ${formatMoney(contract.costBudget)}`),
    budgetBar('Time', elapsedMs, timeoutMs,
      `${formatDuration(elapsedMs)} of ${formatDuration(timeoutMs)}`),
  );
  if (contract.tokenBudget) {
    container.append(el('p', `Token budget: ${integerFormat.format(contract.tokenBudget)}`, 'muted budget-foot'));
  }
}

function budgetBar(label, value, max, text, note) {
  const wrap = el('div', null, 'budget');
  const ratio = Number.isFinite(max) && max > 0 ? value / max : NaN;
  const pct = Number.isFinite(ratio) ? Math.min(100, Math.max(0, ratio * 100)) : 0;
  let tone = 'ok';
  if (ratio >= 1) tone = 'over';
  else if (ratio >= 0.8) tone = 'warn';
  wrap.classList.add(`budget-${tone}`);

  const head = el('div', null, 'budget-head');
  const valueText = el('span', text, 'budget-value');
  if (tone !== 'ok') valueText.append(el('span', tone === 'over' ? ' · exceeded' : ' · near limit', 'budget-flag'));
  head.append(el('span', label, 'budget-label'), valueText);

  const track = el('div', null, 'budget-track');
  track.setAttribute('role', 'progressbar');
  track.setAttribute('aria-label', `${label} used`);
  track.setAttribute('aria-valuemin', '0');
  track.setAttribute('aria-valuemax', '100');
  track.setAttribute('aria-valuenow', String(Math.round(pct)));
  track.setAttribute('aria-valuetext', text);
  const fill = el('div', null, 'budget-fill');
  fill.style.width = `${pct}%`;
  track.append(fill);
  wrap.append(head, track);
  if (note) wrap.append(el('p', note, 'muted budget-note'));
  return wrap;
}

// ---- verdict ----

function renderVerdict(state) {
  const section = $('verdict-section');
  const container = $('verdict');
  const { acceptance } = state;
  const outcome = state.run.outcome;
  if (!acceptance && !outcome) {
    section.hidden = true;
    container.replaceChildren();
    return;
  }
  section.hidden = false;
  const blocks = [];

  const head = el('div', null, 'verdict-head');
  if (outcome) head.append(verdictRow('Result', verdictChip(outcome.result)));
  if (acceptance) {
    head.append(verdictRow('Acceptance', verdictChip(acceptance.verdict)));
    head.append(verdictRow('Next action', el('span', humanize(acceptance.nextAction))));
  }
  if (outcome && outcome.escalated) head.append(verdictRow('Escalated', chip('Yes', 'tone-warn')));
  if (outcome && outcome.failureHandling && outcome.failureHandling.stopCondition) {
    head.append(verdictRow('Stopped by', el('span', humanize(outcome.failureHandling.stopCondition))));
  }
  blocks.push(head);

  if (acceptance && acceptance.gateL1) {
    const l1 = acceptance.gateL1;
    const card = el('div', null, 'gate');
    const title = el('div', null, 'gate-title');
    title.append(el('h4', 'Gate L1 — mechanical checks'), verdictChip(l1.status));
    card.append(title, el('p', `${l1.criteriaPassed} of ${l1.criteriaTotal} criteria passed`));
    if (Array.isArray(l1.failures) && l1.failures.length > 0) {
      const list = el('ul', null, 'gate-failures');
      l1.failures.forEach((f) => {
        const item = el('li');
        item.append(el('span', f.criterionId, 'mono'), el('span', f.message ? ` — ${f.message}` : ''));
        list.append(item);
      });
      card.append(list);
    }
    blocks.push(card);
  }

  if (acceptance && acceptance.gateL2) {
    const l2 = acceptance.gateL2;
    const card = el('div', null, 'gate');
    const title = el('div', null, 'gate-title');
    title.append(el('h4', 'Gate L2 — semantic judges'), verdictChip(l2.status));
    card.append(title);
    const score = typeof l2.score === 'number' ? l2.score.toFixed(2) : '—';
    card.append(el('p', `Score ${score} (threshold ${Number(l2.threshold).toFixed(2)})${l2.holdoutApplied ? ' · holdout applied' : ''}`));
    if (typeof l2.score === 'number') {
      const scale = el('div', null, 'score-scale');
      scale.setAttribute('aria-hidden', 'true');
      const fill = el('div', null, `score-fill ${l2.score >= l2.threshold ? 'is-pass' : 'is-fail'}`);
      fill.style.width = `${Math.min(100, Math.max(0, l2.score * 100))}%`;
      const threshold = el('div', null, 'score-threshold');
      threshold.style.left = `${Math.min(100, Math.max(0, l2.threshold * 100))}%`;
      scale.append(fill, threshold);
      card.append(scale);
    }
    if (Array.isArray(l2.judges) && l2.judges.length > 0) {
      const list = el('ul', null, 'judges');
      l2.judges.forEach((j) => list.append(el('li', `${j.judgeId}: ${Number(j.score).toFixed(2)}`)));
      card.append(list);
    }
    blocks.push(card);
  }

  if (outcome && (outcome.criticVerdict || outcome.criticNotes)) {
    blocks.push(noteCard('Critic', outcome.criticVerdict, outcome.criticNotes));
  }
  if (outcome && (outcome.semanticGrade || outcome.semanticGradeNotes)) {
    blocks.push(noteCard('Grader', outcome.semanticGrade, outcome.semanticGradeNotes));
  }
  container.replaceChildren(...blocks);
}

function verdictRow(term, valueNode) {
  const row = el('div', null, 'verdict-row');
  row.append(el('span', term, 'muted'), valueNode);
  return row;
}

function noteCard(title, verdict, notes) {
  const card = el('div', null, 'gate gate-wide');
  const head = el('div', null, 'gate-title');
  head.append(el('h4', title));
  if (verdict) head.append(verdictChip(verdict));
  card.append(head);
  if (notes) card.append(el('p', notes, 'pre notes'));
  return card;
}

// ---- timeline ----

function actionPath(action) {
  const input = action && action.input && typeof action.input === 'object' ? action.input : {};
  if (typeof input.path === 'string') return input.path;
  if (typeof input.question === 'string') return snippet(input.question, 80);
  return '';
}

function stepCost(entry) {
  return entry.usage && entry.usage.cost ? formatMoney(entry.usage.cost) : '';
}

function stringify(value) {
  if (value === undefined || value === null) return '';
  const text = typeof value === 'string' ? value : JSON.stringify(value, null, 2);
  return text.length > OUTPUT_MAX_CHARS ? `${text.slice(0, OUTPUT_MAX_CHARS)}\n… (${text.length - OUTPUT_MAX_CHARS} more characters)` : text;
}

function renderTimeline(state) {
  const entries = state.ledger;
  const key = `${state.runId}:${entries.length}:${entries.length ? entries[entries.length - 1].finishedAt : ''}`;
  $('timeline-count').textContent = entries.length ? `${entries.length} step${entries.length === 1 ? '' : 's'}` : '';
  const empty = $('timeline-empty');
  if (entries.length === 0) {
    empty.textContent = state.run.mode === 'a_prime'
      ? 'A-prime runs keep no step ledger — this view is empty by design.'
      : isActive(state.run) ? 'No steps recorded yet.' : 'No steps were recorded for this run.';
    empty.hidden = false;
  } else {
    empty.hidden = true;
  }
  if (key === renderedLedgerKey) return;
  renderedLedgerKey = key;

  const list = $('timeline');
  list.replaceChildren(...[...entries].reverse().map((entry) => timelineItem(entry)));
}

function timelineItem(entry) {
  const action = entry.chosenAction || {};
  const result = entry.actualResult || {};
  const verification = entry.verificationResult || {};
  const actor = ACTORS[entry.actorId];
  const item = el('li', null, 'step');
  item.value = entry.stepNumber;
  const details = el('details');
  if (openSteps.has(entry.stepNumber)) details.open = true;
  details.addEventListener('toggle', () => {
    if (details.open) openSteps.add(entry.stepNumber);
    else openSteps.delete(entry.stepNumber);
  });

  const summary = el('summary', null, 'step-summary');
  summary.append(el('span', `#${entry.stepNumber}`, 'step-no'));
  const main = el('span', null, 'step-main');
  main.append(el('span', ACTION_LABELS[action.kind] || action.kind || 'Action', 'step-action'));
  const path = actionPath(action);
  if (path) main.append(el('span', path, 'step-path mono'));
  summary.append(main);

  const badges = el('span', null, 'step-badges');
  if (result.status) badges.append(chip(humanize(result.status), verdictVariant(result.status), { title: 'Action result' }));
  if (verification.status) badges.append(chip(`Verify: ${humanize(verification.status)}`, verdictVariant(verification.status), { title: 'Verification' }));
  if (entry.gate1Verdict && entry.gate1Verdict.verdict) {
    badges.append(chip(`Gate 1: ${humanize(entry.gate1Verdict.verdict)}`, verdictVariant(entry.gate1Verdict.verdict), { title: entry.gate1Verdict.reason || 'Inline critic' }));
  }
  summary.append(badges);

  const meta = el('span', null, 'step-meta muted');
  const wall = toMs(entry.finishedAt) - toMs(entry.startedAt);
  meta.append(el('span', actor ? actor.name : entry.actorId));
  if (Number.isFinite(wall)) meta.append(el('span', formatDuration(wall)));
  const cost = stepCost(entry);
  if (cost) meta.append(el('span', cost));
  summary.append(meta);
  details.append(summary);

  const body = el('div', null, 'step-body');
  const facts = el('dl', null, 'step-facts');
  const fact = (term, value) => {
    if (value === undefined || value === null || value === '') return;
    facts.append(el('dt', term), el('dd', value));
  };
  fact('Actor', entry.actorId);
  fact('Started', formatTime(entry.startedAt));
  fact('Tool time', Number.isFinite(result.durationMs) ? formatDuration(result.durationMs) : '');
  if (entry.usage) {
    fact('Tokens', `${formatTokens(entry.usage.inputTokens)} in · ${formatTokens(entry.usage.outputTokens)} out · `
      + `${formatTokens(entry.usage.cacheReadTokens)} cache read · ${formatTokens(entry.usage.cacheCreationTokens)} cache write`);
  }
  fact('Verification', verification.details);
  if (Array.isArray(verification.criteriaResults) && verification.criteriaResults.length > 0) {
    fact('Criteria', verification.criteriaResults.map((c) => `${c.criterionId}: ${c.status}`).join(', '));
  }
  if (entry.gate1Verdict) fact('Gate 1 reason', entry.gate1Verdict.reason);
  body.append(facts);

  if (action.input && Object.keys(action.input).length > 0) {
    body.append(el('h5', 'Input'), el('pre', stringify(action.input), 'code-block'));
  }
  if (result.error) body.append(el('h5', 'Error'), el('pre', stringify(result.error), 'code-block is-error'));
  if (result.output !== undefined && result.output !== null) {
    body.append(el('h5', 'Output'), el('pre', stringify(result.output), 'code-block'));
  }
  details.append(body);
  item.append(details);
  return item;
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
  const container = $('changes');
  const count = $('changes-count');
  const { diff } = state;
  if (diff === renderedDiff && diff) return;
  renderedDiff = diff;

  if (!diff) {
    count.textContent = '';
    let text = 'Changes are captured after the agent finishes acting.';
    if (!isActive(state.run)) {
      text = state.diffTries >= TERMINAL_ARTIFACT_ATTEMPTS ? 'No changes were captured for this run.' : 'Loading changes…';
    }
    container.replaceChildren(el('p', text, 'muted'));
    renderedDiff = null;
    return;
  }

  const entries = Array.isArray(diff.entries) ? diff.entries : [];
  count.textContent = `${entries.length} file${entries.length === 1 ? '' : 's'}`;
  const nodes = [];
  if (diff.truncated) nodes.push(el('p', 'Some changes were omitted: the snapshot hit its size cap.', 'notice'));
  if (entries.length === 0) nodes.push(el('p', 'The run changed no files.', 'muted'));
  entries.forEach((entry, index) => nodes.push(diffFile(entry, index < 5)));
  container.replaceChildren(...nodes);
}

function diffFile(entry, open) {
  const details = el('details', null, 'diff-file');
  details.open = open;
  const summary = el('summary', null, 'diff-summary');
  const status = String(entry.status || 'modified');
  summary.append(chip(humanize(status), status === 'added' ? 'tone-ok' : status === 'deleted' ? 'tone-bad' : 'tone-accent'));
  summary.append(el('span', entry.path, 'mono diff-path'));

  const ops = lineDiff(entry.beforeContent, entry.afterContent);
  if (ops) {
    const added = ops.filter((o) => o.type === 'add').length;
    const removed = ops.filter((o) => o.type === 'del').length;
    const stats = el('span', null, 'diff-stats');
    stats.append(el('span', `+${added}`, 'diff-plus'), el('span', ` −${removed}`, 'diff-minus'));
    stats.append(srOnly(` (${added} line${added === 1 ? '' : 's'} added, ${removed} removed)`));
    summary.append(stats);
  }
  details.append(summary);

  if (ops) details.append(diffLines(ops));
  else details.append(sideBySide(entry));
  return details;
}

function diffLines(ops) {
  const block = el('div', null, 'diff-lines');
  block.setAttribute('role', 'table');
  block.setAttribute('aria-label', 'Line changes');
  const keep = new Array(ops.length).fill(false);
  ops.forEach((op, i) => {
    if (op.type === 'ctx') return;
    for (let k = Math.max(0, i - DIFF_CONTEXT); k <= Math.min(ops.length - 1, i + DIFF_CONTEXT); k += 1) keep[k] = true;
  });
  if (!ops.some((op) => op.type !== 'ctx')) {
    block.append(el('div', 'No line changes (content identical or whitespace-only line endings).', 'diff-gap'));
    return block;
  }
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
  wrap.append(el('p', 'Too large for a line diff — showing both versions.', 'muted'));
  const grid = el('div', null, 'diff-side-grid');
  const before = el('div');
  before.append(el('h5', 'Before'), el('pre', stringify(entry.beforeContent || '(empty)'), 'code-block'));
  const after = el('div');
  after.append(el('h5', 'After'), el('pre', stringify(entry.afterContent || '(empty)'), 'code-block'));
  grid.append(before, after);
  wrap.append(grid);
  return wrap;
}

// ---------- actions ----------

function setStartPanel(open) {
  $('start-panel').hidden = !open;
  $('new-run-button').setAttribute('aria-expanded', String(open));
  if (open) $('goal').focus();
}

async function onStart(event) {
  event.preventDefault();
  const goal = $('goal').value.trim();
  const workingDir = $('working-dir').value.trim();
  if (!goal || !workingDir) {
    showError($('start-error'), 'Goal and working directory are required.');
    return;
  }
  const request = { goal, workingDir, runMode: $('run-mode').value };
  const channelId = $('channel-id').value.trim();
  if (channelId) request.channelId = channelId;

  $('start-button').disabled = true;
  try {
    const { data: accepted } = await api('/api/runs', { method: 'POST', body: JSON.stringify(request) });
    showError($('start-error'), '');
    rememberDir(workingDir);
    $('goal').value = '';
    setStartPanel(false);
    await refreshList();
    selectViaHash(accepted.runId);
  } catch (err) {
    showError($('start-error'), `Could not start run: ${err.message}`);
  } finally {
    $('start-button').disabled = false;
  }
}

async function onCancel() {
  if (!selectedRunId || !confirm('Cancel this run? The agent stops at its next checkpoint.')) return;
  $('cancel-button').disabled = true;
  try {
    await api(`/api/runs/${encodeURIComponent(selectedRunId)}/cancel`, { method: 'POST' });
    showError($('detail-error'), '');
    scheduleDetail(0);
  } catch (err) {
    showError($('detail-error'), `Could not cancel run: ${err.message}`);
  } finally {
    $('cancel-button').disabled = false;
  }
}

async function onAnswer(event) {
  event.preventDefault();
  const answer = $('answer').value.trim();
  if (!selectedRunId || !answer) {
    showError($('answer-error'), 'An answer is required.');
    return;
  }
  $('answer-button').disabled = true;
  try {
    await api(`/api/runs/${encodeURIComponent(selectedRunId)}/answer`, {
      method: 'POST',
      body: JSON.stringify({ answer }),
    });
    $('answer').value = '';
    showError($('answer-error'), '');
    $('question-panel').hidden = true;
    scheduleDetail(0);
  } catch (err) {
    showError($('answer-error'), `Could not send answer: ${err.message}`);
  } finally {
    $('answer-button').disabled = false;
  }
}

// ---------- wiring ----------

$('start-form').addEventListener('submit', onStart);
$('answer-form').addEventListener('submit', onAnswer);
$('cancel-button').addEventListener('click', onCancel);
$('new-run-button').addEventListener('click', () => setStartPanel($('start-panel').hidden));
$('start-cancel').addEventListener('click', () => { setStartPanel(false); $('new-run-button').focus(); });
$('start-panel').addEventListener('keydown', (event) => {
  if (event.key === 'Escape') { setStartPanel(false); $('new-run-button').focus(); }
});
window.addEventListener('hashchange', () => selectRun(runIdFromHash()));
document.addEventListener('visibilitychange', () => {
  if (document.hidden) return;
  refreshList();
  if (detail && !detail.done && !detailTimer && !detailBusy) scheduleDetail(0);
});

renderRecentDirs();
refreshList();
selectRun(runIdFromHash());
setInterval(refreshList, LIST_POLL_MS);
