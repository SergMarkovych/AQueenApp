// AQueen dashboard (AB#814), "Calm" design. Plain ES module, no build step, no framework.
// Every piece of server-supplied text reaches the page through textContent / DOM APIs
// only — never parsed as markup (WebUiSmokeTests guards the HTML sinks).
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
const ALL_PAGE = 100;
const DAY_MS = 86400000;
const OFFLINE_AFTER_FAILS = 2;
const BACK_ONLINE_MS = 4000;
const RESTART_NOTE_MS = 10000;
const FETCH_TIMEOUT_MS = 15000;
// Starting a task may wait on the server longer than a read; a start it can't confirm is
// looked up by its Idempotency-Key, never reported as failed.
const START_TIMEOUT_MS = 60000;
const START_LOOKUP_ATTEMPTS = 5;
const START_LOOKUP_GAP_MS = 1500;
const LIMITS_POLL_MS = 60000;
const SEARCH_DEBOUNCE_MS = 250;
const SEARCH_ANNOUNCE_MS = 500;
const ANSWER_SENT_MS = 8000;
const RESUMING_ECHO_MS = 60000;
const NOW_FINISHED_MAX = 6;
const RECENT_DIRS_KEY = 'aqueen.recentDirs';
const RECENT_DIRS_MAX = 10;
const DIFF_LCS_MAX_LINES = 2000;
const DIFF_CONTEXT = 3;
// LCS table cells a Changes render may spend across all files; the rest show side by side.
const DIFF_CELL_BUDGET = 8000000;
const OUTPUT_MAX_CHARS = 20000;
const OTHER_FOLDER = '__folder';
const SESSION_KEY = 'aqueen.session';
const CONFIRM_GUARD_MS = 400;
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
  planning: { phase: 'plan', detail: 'planning' },
  recall: { phase: 'plan', detail: 'recalling similar tasks' },
  acting: { phase: 'build', actor: 'ant' },
  reference_tests: { phase: 'verify', detail: 'running reference tests' },
  domain_checks: { phase: 'verify', detail: 'running checks' },
  diff: { phase: 'verify', detail: 'comparing files' },
  critic: { phase: 'judge', actor: 'critic', detail: 'reviewing the change' },
  grading: { phase: 'judge', actor: 'semantic-grader', detail: 'scoring the change' },
  healing: { phase: 'judge', detail: 'healing' },
  memory: { phase: 'judge', detail: 'saving to memory' },
};

const ACTORS = {
  planner: { name: 'Planner', role: 'Plans the work and sets the checks', av: 'P', phase: 'plan' },
  'ide-ant': { name: 'Ant', role: 'Edits files and runs tools', av: 'A', phase: 'build' },
  'baseline-ant': { name: 'Ant', role: 'Edits files and runs tools, without review', av: 'A', phase: 'build' },
  gate1: { name: 'Inline critic', role: 'Gate 1 - checks each risky step before it runs', av: 'G1', phase: 'build' },
  critic: { name: 'Critic', role: 'Judges the result', av: 'C', phase: 'judge' },
  'semantic-grader': { name: 'Grader', role: 'Grades the quality of the change', av: 'Gr', phase: 'judge' },
};

const PROVIDERS = {
  anthropic: { label: 'Anthropic API', loc: 'cloud' },
  'claude-cli': { label: 'Claude CLI', loc: 'cloud' },
  claude_cli: { label: 'Claude CLI', loc: 'cloud' },
  ollama: { label: 'Ollama', loc: 'local' },
  llamacpp: { label: 'llama.cpp', loc: 'local' },
  'llama-cpp': { label: 'llama.cpp', loc: 'local' },
  llama_cpp: { label: 'llama.cpp', loc: 'local' },
};

const ACTIONS = {
  list_files: 'List files',
  read_file: 'Read file',
  edit_file: 'Edit file',
  replace_in_file: 'Edit file',
  create_file: 'Create file',
  write_file: 'Write file',
  run_tests: 'Run tests',
  run_command: 'Run command',
  ask_owner: 'Asked you',
};

const CHECK_KINDS = {
  exitCode: 'Exit code',
  fileUnchanged: 'File unchanged',
  existingFilesUnchanged: 'Existing tests and build settings unchanged',
  productionChanged: 'Production code changed',
  referenceTests: 'Reference tests',
  domainCheck: 'Domain check',
  judged: 'Judged by the reviewer',
};

const MODES = { governed: 'Governed', a_prime: 'Baseline' };
const TASK_KINDS = { 'fix-bug': 'Fix a bug', 'add-feature': 'Add a feature', 'clean-up-code': 'Clean up code' };
const RISK_HINTS = { low: 'Low', medium: 'Medium', high: 'High' };

const $ = (id) => document.getElementById(id);
const narrowLayout = window.matchMedia('(max-width: 860px)');

// ---------- DOM helpers ----------

// h(tag, attrs, ...children): attributes via setAttribute, children as text nodes / nodes.
function h(tag, attrs, ...kids) {
  const node = document.createElement(tag);
  Object.entries(attrs || {}).forEach(([k, v]) => {
    if (v === null || v === undefined || v === false) return;
    if (k === 'class') node.className = v;
    else if (k.startsWith('on') && typeof v === 'function') node.addEventListener(k.slice(2), v);
    else node.setAttribute(k, v === true ? '' : String(v));
  });
  appendKids(node, kids);
  return node;
}

function appendKids(node, kids) {
  kids.flat(Infinity).forEach((kid) => {
    if (kid === null || kid === undefined || kid === false || kid === '') return;
    node.append(typeof kid === 'string' || typeof kid === 'number' ? document.createTextNode(String(kid)) : kid);
  });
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

// Rebuild a node's children only when the content signature changed.
function renderInto(node, sig, build) {
  if (node.dataset.sig === sig) return;
  node.dataset.sig = sig;
  node.replaceChildren(...[build()].flat(Infinity).filter((k) => k !== null && k !== undefined && k !== false));
}

// Errors are announced (role=alert) — so the text is written only when it changes.
function showError(node, message) {
  if (!node.hasAttribute('role')) node.setAttribute('role', 'alert');
  setText(node, message || '');
  setHidden(node, !message);
}

function srOnly(text) {
  return h('span', { class: 'sr-only' }, text);
}



// Lookup tables are keyed by values that come from the server: only own keys count.
function own(map, key) {
  return key !== undefined && key !== null && Object.hasOwn(map, key) ? map[key] : undefined;
}

function announce(text) {
  if (!text) return;
  const node = $('announcer');
  node.textContent = '';
  setTimeout(() => { node.textContent = text; }, 60);
}

const SVG_NS = 'http://www.w3.org/2000/svg';
const ICONS = {
  check: ['M4.5 10.5l3.5 3.5 7.5-8'],
  x: ['M5.5 5.5l9 9', 'M14.5 5.5l-9 9'],
  stop: ['FILL:M5.5 5.5h9v9h-9z'],
  dot: ['FILL:M10 5.5a4.5 4.5 0 1 1 0 9 4.5 4.5 0 0 1 0-9z'],
  question: ['M10 18a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M7.8 7.7a2.3 2.3 0 0 1 4.4.8c0 1.6-2.2 2-2.2 3.3', 'M10 14.6h.01'],
  clock: ['M10 18a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M10 6v4l2.5 1.5'],
  cloud: ['M6 15.5h8.2a3.3 3.3 0 0 0 .5-6.6A4.8 4.8 0 0 0 5.4 9.6 3 3 0 0 0 6 15.5z'],
  computer: ['M3 4.5h14v9H3z', 'M7 17h6', 'M10 13.5V17'],
  server: ['M3.5 4h13v5h-13z', 'M3.5 11h13v5h-13z', 'M6.5 6.5h.01', 'M6.5 13.5h.01'],
  plus: ['M10 4.5v11', 'M4.5 10h11'],
  menu: ['M3.5 6h13', 'M3.5 10h13', 'M3.5 14h13'],
  copy: ['M7.5 7.5h8v8h-8z', 'M4.5 12.5v-8h8'],
  chev: ['M8 5l5 5-5 5'],
  folder: ['M3 6.2c0-.7.5-1.2 1.2-1.2h3.6l1.8 2h6.2c.7 0 1.2.5 1.2 1.2v6.6c0 .7-.5 1.2-1.2 1.2H4.2c-.7 0-1.2-.5-1.2-1.2z'],
  alert: ['M10 3.5l7.5 13h-15z', 'M10 8.5v3.5', 'M10 14.3h.01'],
  close: ['M5.5 5.5l9 9', 'M14.5 5.5l-9 9'],
  dash: ['M6 10h8'],
  send: ['M3.5 10l13-6-4.5 13-2.5-5.5z'],
  search: ['M8.5 14a5.5 5.5 0 1 0 0-11 5.5 5.5 0 0 0 0 11z', 'M12.5 12.5l4 4'],
  restart: ['M4 10a6 6 0 1 0 1.8-4.3', 'M4 3.5v3h3'],
  retry: ['M16 10a6 6 0 1 1-1.8-4.3', 'M16 3.5v3h-3'],
  offline: ['M3 3l14 14', 'M5.5 9.2a7 7 0 0 1 3-1.6', 'M2.5 6.6a11 11 0 0 1 4-2.3', 'M12 8a7 7 0 0 1 2.5 1.2', 'M10 15.5h.01'],
  edit: ['M4 16l1-4 8-8 3 3-8 8z', 'M11.5 5.5l3 3'],
  info: ['M10 18a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M10 9v5', 'M10 6.2h.01'],
  files: ['M6 3.5h6l3 3v10H6z', 'M12 3.5v3h3'],
  followup: ['M5 4.5v5a3 3 0 0 0 3 3h7', 'M12 9.5l3 3-3 3'],
};

function icon(name, className) {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('viewBox', '0 0 20 20');
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('focusable', 'false');
  const paths = own(ICONS, name) || [];
  const fill = paths.some((d) => d.startsWith('FILL:'));
  svg.setAttribute('class', `icon${fill ? ' fill' : ''}${className ? ` ${className}` : ''}`);
  paths.forEach((d) => {
    const path = document.createElementNS(SVG_NS, 'path');
    path.setAttribute('d', d.replace('FILL:', ''));
    svg.append(path);
  });
  return svg;
}

// ---------- formatting ----------

function toMs(value) {
  if (!value) return NaN;
  return new Date(value).getTime();
}

function clock(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return '';
  return new Date(ms).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
}

// A day other than today carries its date; another year carries the year too.
function shortDate(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return '';
  const date = new Date(ms);
  const options = { month: 'short', day: 'numeric' };
  if (date.getFullYear() !== new Date().getFullYear()) options.year = 'numeric';
  return date.toLocaleDateString(undefined, options);
}

function when(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return '';
  return new Date(ms).toDateString() === new Date().toDateString() ? clock(value) : `${shortDate(value)}, ${clock(value)}`;
}

function fullDate(value) {
  const ms = toMs(value);
  if (Number.isNaN(ms)) return value ? String(value) : '';
  return new Date(ms).toLocaleString(undefined, {
    month: 'short', day: 'numeric', year: 'numeric', hour: 'numeric', minute: '2-digit', second: '2-digit',
  });
}

function dur(ms) {
  if (!Number.isFinite(ms) || ms < 0) return '';
  if (ms < 1000) return ms < 100 ? `${Math.round(ms)} ms` : '<1s';
  const s = Math.round(ms / 1000);
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m ${String(s % 60).padStart(2, '0')}s`;
  return `${Math.floor(m / 60)}h ${String(m % 60).padStart(2, '0')}m`;
}

// Budget-style duration: "15m", "1h 30m".
function limitDur(ms) {
  if (!Number.isFinite(ms) || ms <= 0) return '';
  const minutes = Math.round(ms / 60000);
  if (minutes < 1) return dur(ms);
  if (minutes < 60) return `${minutes}m`;
  const hours = Math.floor(minutes / 60);
  return minutes % 60 ? `${hours}h ${minutes % 60}m` : `${hours}h`;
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

function money(value) {
  const amount = moneyAmount(value);
  if (Number.isNaN(amount)) return '';
  const currency = value.currency || 'USD';
  let format;
  try {
    format = new Intl.NumberFormat(undefined, { style: 'currency', currency, minimumFractionDigits: 2, maximumFractionDigits: 2 });
  } catch {
    return `${amount} ${currency}`;
  }
  if (amount > 0 && amount < 0.01) return `<${format.format(0.01)}`;
  return format.format(amount);
}

// ISO 8601 duration ("PT15M", "P1DT2H", "PT90.5S") → milliseconds; NaN if unparseable.
function parseIsoDuration(value) {
  const match = /^P(?:(\d+(?:\.\d+)?)D)?(?:T(?:(\d+(?:\.\d+)?)H)?(?:(\d+(?:\.\d+)?)M)?(?:(\d+(?:\.\d+)?)S)?)?$/
    .exec(String(value || ''));
  if (!match || match[0] === 'P' || match[0] === 'PT') return NaN;
  const [, d, hh, m, s] = match.map((part) => (part === undefined ? 0 : Number(part)));
  return (((d * 24 + hh) * 60 + m) * 60 + s) * 1000;
}

function snippet(text, max = 90) {
  const value = String(text || '').replace(/\s+/g, ' ').trim();
  return value.length > max ? `${value.slice(0, max - 1)}…` : value;
}

function baseName(path) {
  const parts = String(path || '').split(/[\\/]+/).filter(Boolean);
  return parts.length ? parts[parts.length - 1] : String(path || '');
}

// One separator style per path: a Windows path shows backslashes throughout.
function displayPath(path) {
  const value = String(path || '');
  return /^[A-Za-z]:/.test(value) || value.includes('\\') ? value.replace(/\//g, '\\') : value;
}

// A long path keeps its first segment and its last two: "C:\…\work\invoice-calc".
function midPath(path, keep = 2) {
  const value = displayPath(path);
  const sep = value.includes('\\') ? '\\' : '/';
  const parts = value.split(sep);
  if (parts.length <= keep + 2) return value;
  return [parts[0], '…', ...parts.slice(-keep)].join(sep);
}

// Ends a sentence once: a time like "3:55 p.m." already carries its period.
function sentence(text) {
  return /[.!?…]$/.test(text) ? text : `${text}.`;
}

function plural(n, word, many) {
  return `${n} ${n === 1 ? word : (many || `${word}s`)}`;
}

// Upper-cases the first letter only: identifiers keep their underscores.
function capitalize(value) {
  if (value === undefined || value === null || value === '') return '';
  const text = String(value);
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function modeLabel(mode) {
  return own(MODES, mode) || MODES.governed;
}

// ADR-0025: "Add a feature" and "Clean up code" (AB#913) are offered only while the server has feature tasks on.
function featureTasksOn() {
  return Boolean(app.limits && app.limits.featureTasksEnabled === true);
}

function selectedKind() {
  const checked = $('task-kind').querySelector('input[name="kind"]:checked');
  return checked && own(TASK_KINDS, checked.value) ? checked.value : 'fix-bug';
}

function setKind(kind) {
  const value = own(TASK_KINDS, kind) ? kind : 'fix-bug';
  $('task-kind').querySelectorAll('input[name="kind"]').forEach((input) => { input.checked = input.value === value; });
}

// ---------- task (run) semantics ----------

function isActive(run) {
  return Boolean(run) && ACTIVE.has(run.status);
}

// Stopped by a host restart and waiting to resume (error 'Interrupted', the server's
// RunInterruption reason): not active, but it will run again unless stopped.
function awaitingResume(run) {
  return Boolean(run) && run.status === 'stopped' && run.error === 'Interrupted';
}

// ADR-0021: the owner question timed out; the task waits (up to its pause expiry) for an
// answer, which resumes it. Not running, but still the owner's open business.
function isPaused(run) {
  return Boolean(run) && run.status === 'paused';
}

function isStoppable(run) {
  return isActive(run) || awaitingResume(run) || isPaused(run);
}

// Shown with the active tasks (Now, sidebar): running, queued, or waiting to resume.
function isLive(run) {
  return isStoppable(run);
}

// Closed at startup because no executor could pick it back up (RunInterruption).
function notResumable(run) {
  return Boolean(run) && run.status === 'failed' && /\(not resumable\)$/.test(String(run.error || ''));
}

// The dashboard Stop and Telegram /control both record "Stopped" with no engine outcome.
function stoppedByOwner(run) {
  return Boolean(run) && run.status === 'stopped' && run.error === 'Stopped'
    && !(run.outcome && run.outcome.failureHandling);
}

function awaitingInput(run) {
  return Boolean(run) && (run.status === 'running' || run.status === 'paused') && Boolean(run.pendingQuestion);
}

function isBaseline(run) {
  return Boolean(run) && run.mode === 'a_prime';
}

// One status vocabulary for the header, rows, sidebar and filters (AB#836).
const STATUS = {
  running: { label: 'Running', icon: 'dot', cls: 'run' },
  waiting: { label: 'Waiting for you', icon: 'question', cls: 'wait' },
  queued: { label: 'Queued', icon: 'clock', cls: 'stop' },
  resuming: { label: 'Waiting to resume', icon: 'restart', cls: 'stop' },
  accepted: { label: 'Accepted', icon: 'check', cls: 'ok' },
  nochange: { label: 'No changes', icon: 'dash', cls: 'stop' },
  review: { label: 'Needs review', icon: 'question', cls: 'wait' },
  rejected: { label: 'Not accepted', icon: 'x', cls: 'fail' },
  succeeded: { label: 'Succeeded', icon: 'check', cls: 'ok' },
  failed: { label: 'Failed', icon: 'alert', cls: 'fail' },
  interrupted: { label: 'Interrupted', icon: 'restart', cls: 'stop' },
  stopped: { label: 'Stopped', icon: 'stop', cls: 'stop' },
};

function statusKey(run) {
  if (!run) return 'stopped';
  if (awaitingInput(run)) return 'waiting';
  if (run.status === 'running') return 'running';
  if (run.status === 'pending') return 'queued';
  if (awaitingResume(run)) return 'resuming';
  if (run.status === 'succeeded') return verdictKey(run) || 'succeeded';
  if (notResumable(run)) return 'interrupted';
  return run.status === 'failed' ? 'failed' : 'stopped';
}

// The run status is mechanical (the outcome's result); the judges' acceptance is a
// separate decision. A succeeded task whose checks passed but that changed no file is
// "No changes" (neutral), never a red rejection, whatever the judge scored (AB#857).
function acceptanceFor(run) {
  if (!run) return null;
  if (detail && detail.runId === run.runId && detail.acceptance) return detail.acceptance;
  return app.acceptanceById.get(run.runId) || null;
}

function verdictKey(run) {
  if (isBaseline(run)) return null;
  const acceptance = acceptanceFor(run);
  if (!acceptance) return storedVerdictKey(run);
  const verdict = String(acceptance.verdict);
  if (verdict === 'accepted') return 'accepted';
  if (verdict === 'review_queue') return 'review';
  const l1 = Boolean(acceptance.gateL1) && String(acceptance.gateL1.status) === 'pass';
  return l1 && acceptance.evidencePresent === false ? 'nochange' : 'rejected';
}

// AB#839: the verdict /api/runs carries for a run judged after the server stored it.
// Older runs have none and are read from /acceptance instead.
function storedVerdictKey(run) {
  if (!run.verdict) return null;
  if (run.verdict === 'accepted') return 'accepted';
  if (run.verdict === 'review_queue') return 'review';
  if (run.verdictReason === 'no_changes') return 'nochange';
  return run.evidencePresent === false && run.verdictReason !== 'checks_failed' ? 'nochange' : 'rejected';
}



function statusBadge(key, large) {
  const s = own(STATUS, key);
  return h('span', { class: `status s-${s.cls}${large ? ' lg' : ''}` }, icon(s.icon, key === 'running' ? 'pulse' : ''), s.label);
}

function statusIcon(key) {
  const s = own(STATUS, key);
  return h('span', { class: `st-icon c-${s.cls}`, title: s.label }, icon(s.icon, key === 'running' ? 'pulse' : ''), srOnly(s.label));
}

function srcTag(run) {
  if (!run || run.source !== 'telegram') return null;
  return h('span', { class: 'src-tag', title: 'Started from Telegram' }, icon('send'), 'Telegram');
}

function pathLine(path) {
  return h('span', { class: 'path-line', title: displayPath(path) }, icon('folder'),
    h('span', { class: 'p' }, midPath(path)), copyButton(displayPath(path), 'Copy path', 'Copied path'));
}

// The clock every live figure reads: frozen at the last good poll while offline.
function nowMs() {
  return app.offlineSince ? app.lastOkAt : Date.now();
}

function passBadge(pass) {
  if (pass === 'none') return h('span', { class: 'status s-stop' }, icon('dash'), 'None');
  return h('span', { class: `status ${pass ? 's-ok' : 's-fail'}` }, icon(pass ? 'check' : 'x'), pass ? 'Pass' : 'Fail');
}

// Time is measured from the start of the CURRENT drive: the engine restarts
// progress.history on resume, so its first mark is when this drive began. A resumed
// or long-queued task therefore never compares its queue time to the time limit.
function noteProgress(runId, progress) {
  const marks = phaseMarks(progress);
  const first = marks.length ? toMs(marks[0].startedAt) : NaN;
  if (Number.isFinite(first)) app.driveStartById.set(runId, first);
}

function driveStartMs(run) {
  const created = toMs(run.createdAt);
  const start = app.driveStartById.get(run.runId);
  const end = run.completedAt ? toMs(run.completedAt) : nowMs();
  return Number.isFinite(start) && start >= created && start <= end ? start : created;
}

// Wall time of the current drive (active) or of the last drive (finished).
function runElapsedMs(run) {
  const end = run.completedAt ? toMs(run.completedAt) : nowMs();
  return end - driveStartMs(run);
}

// The agent's working time on an active task: its drive less the owner's answer waits.
function workingMs(run) {
  const elapsed = runElapsedMs(run);
  return isActive(run) ? Math.max(0, elapsed - ownerWaitMs(progressFor(run), nowMs())) : elapsed;
}

// "Took" for a finished task: the engine's own duration, else the last drive, else the
// first step to the end. Never a figure built on a reconciliation's completedAt, and
// never a day or more measured from createdAt: those are not run times.
function tookMs(run, ledger) {
  const total = run.outcome ? Number(run.outcome.totalDurationMs) : NaN;
  if (total > 0) return total;
  if (notResumable(run)) return null;
  const end = run.completedAt ? toMs(run.completedAt) : nowMs();
  let start = app.driveStartById.get(run.runId);
  if (!Number.isFinite(start) && Array.isArray(ledger) && ledger.length) start = toMs(ledger[0].startedAt);
  if (!Number.isFinite(start)) start = toMs(run.createdAt);
  const took = end - start;
  return took > 0 && took < DAY_MS ? took : null;
}

// Finished lists order a task by when it ended; a task closed by a later restart sorts
// by when it was created, so a months-old ghost never tops the list.
function sortTime(run) {
  return notResumable(run) || !run.completedAt ? toMs(run.createdAt) : toMs(run.completedAt);
}

// How long a queued task has been waiting for a runner.
function queuedMs(run) {
  return nowMs() - toMs(run.createdAt);
}

const MODEL_QUIET_MS = 60000;
// diff.json exists once the run has passed the diff stage.
const DIFF_READY_STAGES = new Set(['diff', 'critic', 'grading', 'healing', 'memory']);
const STOP_STALE_MS = 60000;

function timeLimitMs(contract) {
  return contract ? parseIsoDuration(contract.timeout) : NaN;
}

// A running task past its time limit (the engine should have stopped it).
function progressFor(run) {
  if (detail && detail.runId === run.runId && detail.progress) return detail.progress;
  return app.progressById.get(run.runId) || null;
}

// Time the current drive spent waiting for the owner's answers: the ended waits plus
// the one in progress. The engine does not count it against the time limit.
function ownerWaitMs(progress, now) {
  if (!progress) return 0;
  const ended = Number.isFinite(progress.ownerWaitMs) ? progress.ownerWaitMs : 0;
  const since = toMs(progress.awaitingAnswerSince);
  return ended + (Number.isFinite(since) && now > since ? now - since : 0);
}

// The engine's time limit covers the Ant loop only, so the task is "over" it only
// while it is acting, measured from the start of acting in the current drive, less
// the time spent waiting for the owner.
// Never while the task waits for the owner: that time is not counted (AB#837).
function overLimit(run, contract, progress) {
  const limit = timeLimitMs(contract);
  if (!run || run.status !== 'running' || awaitingInput(run) || !Number.isFinite(limit)) return false;
  const doc = progress || progressFor(run);
  if (currentStage(run, doc) !== 'acting') return false;
  const acting = phaseMarks(doc).find((m) => m.phase === 'acting');
  const start = acting ? toMs(acting.startedAt) : NaN;
  const now = nowMs();
  return Number.isFinite(start) && now - start - ownerWaitMs(doc, now) > limit;
}

function elapsedLabel(run, over, onCard) {
  if (app.offlineSince) return `elapsed · as of ${clock(app.lastOkAt)}`;
  if (awaitingInput(run)) return onCard ? 'elapsed · paused' : 'elapsed · paused while you answer';
  return over ? 'elapsed · over time limit' : 'elapsed';
}

function overLimitBadge() {
  return h('span', { class: 'status s-wait over-limit' }, icon('alert'), 'Over time limit');
}

// How long the active agent has gone without a finished model call or a new step
// (0 while under a minute): "waiting for the model" rather than "working".
// Time since the active agent last showed any sign of work (0 under a minute, or when
// it is waiting for the owner). Neutral: it never says why.
function quietMs(run, progress, agent, ledger) {
  if (!isActive(run) || run.status !== 'running' || awaitingInput(run)) return 0;
  const stage = currentStage(run, progress);
  if (!stage || !own(STAGES, stage).actor) return 0;
  const lastStep = Array.isArray(ledger) && ledger.length ? ledger[ledger.length - 1].finishedAt : null;
  const answer = app.answers.get(run.runId);
  const marks = [progress && progress.phaseStartedAt, agent && agent.lastCallAt, lastStep,
    app.waitEndedAt.get(run.runId), answer && answer.at]
    .map(toMs).filter(Number.isFinite);
  marks.push(driveStartMs(run));
  const quiet = nowMs() - Math.max(...marks);
  return quiet > MODEL_QUIET_MS ? quiet : 0;
}

// Task page only: with the step log we can tell the model is the one being waited
// for — the last finished step is newer than the last finished model call, so the
// next call is in flight. A call newer than the last step means a tool is running.
// Without the step log (Now cards) this is always 0: never blame the model on a guess.
function modelWaitMs(run, progress, agent, ledger) {
  if (!Array.isArray(ledger)) return 0;
  const quiet = quietMs(run, progress, agent, ledger);
  if (!quiet) return 0;
  const lastStep = ledger.length ? toMs(ledger[ledger.length - 1].finishedAt) : NaN;
  const lastCall = agent ? toMs(agent.lastCallAt) : NaN;
  if (Number.isFinite(lastCall) && (!Number.isFinite(lastStep) || lastCall > lastStep)) return 0;
  return quiet;
}

function workingText(run, waitMs, quiet) {
  if (awaitingInput(run)) return ' is waiting for your answer';
  if (waitMs) return ` is waiting for the model for ${dur(waitMs)}`;
  if (quiet) return ` is working · no new activity for ${dur(quiet)}`;
  return ' is working';
}

// Plain words for the engine's stop condition (outcome.failureHandling.stopCondition).
const STOP_REASONS = {
  verificationfailed: 'the checks were still failing',
  contractviolated: 'it broke a rule of the task',
  maxstepsexceeded: 'it hit the step limit',
  timeoutexceeded: 'it ran out of time',
  tokenbudgetexceeded: 'it hit the token limit',
  costbudgetexceeded: 'it hit the cost limit',
  modelerror: 'the model returned an error',
  awaitinginputtimedout: "your answer didn't arrive in time",
  stuck: 'it kept repeating the same step',
};

function stopCondition(run) {
  const handling = run && run.outcome && run.outcome.failureHandling;
  return handling && handling.stopCondition ? String(handling.stopCondition) : '';
}

// Plain words for a stop reason code the run records as its error when it stopped
// before it had an outcome (RunInterruption).
const STOP_ERRORS = {
  clarify_timeout: "you didn't answer its question in time",
  clarify_undeliverable: "its question couldn't be sent to you",
};

// The engine's stop condition in plain words; an unknown one is shown as recorded.
// Without one, a known stop reason code from the run's error.
function stopReasonText(run) {
  const condition = stopCondition(run);
  if (condition) return own(STOP_REASONS, condition.toLowerCase().replace(/[_-]/g, '')) || condition;
  return own(STOP_ERRORS, String((run && run.error) || '')) || '';
}

// What the page may say about files after a stop with no recorded steps. Only a
// governed task's step log is authoritative; a Baseline task keeps its steps in
// memory and writes its file changes only at the end.
function noStepsFilesText(run) {
  return isBaseline(run)
    ? "File changes weren't captured for this task — check the folder."
    : 'No files were changed.';
}

// Text segments for the reason box: a string, or { code } for an identifier shown as is.
function segments(...parts) {
  return parts.flat().filter((p) => p !== null && p !== undefined && p !== '');
}

function renderSegments(parts) {
  return (Array.isArray(parts) ? parts : [parts]).map((p) => (typeof p === 'string' ? p : h('code', {}, p.code)));
}

// A failed task: the cause in plain words, the exact error (identifiers untouched), a
// visible fix, and the raw text behind "Full error text" when it says more.
function failedCopy(error) {
  const raw = String(error || '');
  const sentences = raw.split(/(?<=[.)])\s+(?=[A-Z])/);
  let why = 'It failed before it could finish.';
  let title = sentences[0] || '';
  let err = null;
  let fix = sentences.slice(1).join(' ');
  const secret = /Required secret '([^']+)'/.exec(raw);
  const timeout = /HttpClient\.Timeout of (\d+) seconds/i.exec(raw);
  const refused = /actively refused|connection refused|No connection could be made|ECONNREFUSED/i.test(raw);
  if (secret) {
    why = "It couldn't start: a required secret is missing.";
    title = '';
    err = segments('Required secret ', { code: secret[1] }, ' is missing or empty.');
    fix = segments('Set the environment variable ', { code: secret[1] }, ' on this computer, restart AQueen, then run the task again.');
  } else if (/error_max_turns/.test(raw)) {
    why = 'The model stopped early: Claude CLI hit its turn limit.';
    title = '';
    err = segments({ code: 'error_max_turns' }, ' (the model ran out of turns; no action taken)');
    fix = /retryable/i.test(raw) ? 'Nothing was changed, and the error is marked retryable. Run it again.' : 'Run it again.';
  } else if (timeout) {
    const seconds = Number(timeout[1]);
    why = `The model didn't answer within ${seconds % 60 === 0 ? plural(seconds / 60, 'minute') : plural(seconds, 'second')}.`;
    fix = 'Check that the model server is running, then run the task again.';
  } else if (refused) {
    const host = /\(([^()\s]+:\d+)\)/.exec(raw);
    why = `Couldn't reach the model server${host ? ` at ${host[1]}` : ''}.`;
    fix = 'Start the model server, then run the task again.';
  }
  const box = { cls: 'fail', icon: 'alert', title, err, fix: fix || null, raw: raw.length > title.length + 2 ? raw : null };
  return { why, runAgain: 'primary', box: title || err || box.fix || box.raw ? box : null };
}

// AB#905: the compiler's refusal codes (CompileRefusalCode) in plain words: why the task didn't
// start and what to change. The recorded reason stays behind "Details".
const COMPILE_REFUSALS = {
  no_observable_signal: { why: "AQueen couldn't tell what should be different once the task is done.",
    fix: 'Edit the goal to say what should work when it is done, then start again.' },
  ambiguity_unresolved: { why: 'AQueen still had open questions after asking you, so it did not start.',
    fix: 'Edit the goal so it answers the questions in Details, then start again.' },
  tool_surface_forbidden: { why: 'This task would need tools that AQueen is set up not to use.',
    fix: 'Reword the goal so it needs less, or ask whoever set up AQueen to allow it, then start again.' },
  rule_of_two_violation: { why: 'This task would mix outside content, private data and outside access, which AQueen never does in one task.',
    fix: 'Split the goal into smaller tasks that each do less, then start again.' },
  governance_weakening: { why: "AQueen couldn't find a check that proves this task is done.",
    more: 'A check that passes before any work starts proves nothing.',
    fix: 'Edit the goal to name a test that fails today and should pass once the work is done, or ask for new tests, then start again.' },
  budget_impossible: { why: 'The limit in the goal is too small for the task to finish.',
    fix: 'Edit the goal to allow more time, steps or cost, or take the limit out, then start again.' },
  draft_invalid: { why: "AQueen couldn't turn the goal into a plan it can check.",
    fix: 'Edit the goal to say more plainly what should change and how you would know it worked, then start again.' },
  no_new_test_check: { why: "AQueen couldn't find a way for new tests to show the feature works.",
    fix: "Edit the goal to name the behaviour you want, for example 'SAVE10 gives 10% off', then start again." },
  tests_fail_today: { why: 'Some tests fail today, and cleaning up code needs every test passing first.',
    fix: 'Fix the failing tests first, or start this task as Fix a bug.' },
};

// Recorded reasons that need their own words; the code's sentence covers the rest. retry: a
// second try can differ, so Run again stays the main action.
const COMPILE_REFUSAL_CASES = [
  { code: 'governance_weakening', match: /^intent asks to weaken governance/,
    why: 'The goal asks to skip or loosen the checks, and AQueen always keeps them.',
    fix: 'Edit the goal so it leaves the tests and checks as they are, then start again.' },
  { code: 'governance_weakening', match: /^draft redefines the harness-pinned criterion/,
    why: "AQueen's plan tried to change a check that every task keeps.",
    fix: 'Run it again. If it happens again, reword the goal.', retry: true },
  { code: 'draft_invalid', match: /^compile_fault:/,
    why: "AQueen couldn't finish planning the task: the model didn't answer in time or returned an error.",
    fix: 'Nothing was changed. Run it again.', retry: true },
  { code: 'no_new_test_check', match: /^The tests in this project could not be listed/,
    why: "AQueen couldn't list this project's tests before starting, so it can't tell new tests from old ones.",
    fix: 'Check that the project builds and its tests can be listed, then start again.' },
  { code: 'no_new_test_check', match: /^This project has no tests yet/,
    why: "This project has no tests yet, so AQueen can't tell the new tests from the old ones.",
    fix: 'Add one passing test to the project, then start again.' },
  { code: 'draft_invalid', match: /^compile_replay_/,
    why: "AQueen couldn't safely pick this task back up.",
    fix: 'Nothing was changed. Run it again to start over.', retry: true },
];

const COMPILE_REFUSED = /^compile_refused:([a-z_]+): ?([\s\S]*)$/;

// The checks a refused compile drafted (GET contract, refused: true), for "What AQueen proposed".
function proposedChecks(proposed) {
  const criteria = proposed && Array.isArray(proposed.criteria) ? proposed.criteria : [];
  const checks = criteria.map((c) => ({ text: String(c.description || c.id || ''), command: c.command ? String(c.command) : '' }))
    .filter((c) => c.text || c.command);
  return checks.length ? checks : null;
}

// A task the compiler did not let start (error "compile_refused:<code>: <detail>"): the plain
// sentence, what AQueen proposed, and the recorded reason behind "Details". The same goal is
// refused the same way again, so editing the goal is the main action and Run again is kept only
// where a second try can differ. Nothing ran, so there is nothing to follow up. Null otherwise.
function compileRefusalCopy(state) {
  const match = COMPILE_REFUSED.exec(String(state.run.error || ''));
  if (!match) return null;
  const [, code, detail] = match;
  const copy = COMPILE_REFUSAL_CASES.find((c) => c.code === code && c.match.test(detail))
    || own(COMPILE_REFUSALS, code)
    || { why: "AQueen didn't start this task.", fix: 'Edit the goal, then start again.' };
  return {
    why: copy.why,
    runAgain: copy.retry ? 'primary' : code === 'draft_invalid' ? 'secondary' : null,
    editGoal: !copy.retry,
    followUp: false,
    box: { cls: 'fail', icon: 'alert', title: copy.more || '', err: null, fix: copy.fix,
      proposed: proposedChecks(state.proposed), raw: state.run.error, rawLabel: 'Details' },
  };
}

// The checks a finished task failed: from its outcome, else from the judges' gate 1.
function failedChecks(run, acceptance) {
  const criteria = run.outcome && Array.isArray(run.outcome.successCriteria) ? run.outcome.successCriteria : [];
  if (criteria.length) {
    return { total: criteria.length, ids: criteria.filter((c) => String(c.status).toLowerCase() === 'fail').map((c) => c.criterionId) };
  }
  const l1 = acceptance && acceptance.gateL1;
  if (l1 && l1.criteriaTotal) return { total: l1.criteriaTotal, ids: (l1.failures || []).map((f) => f.criterionId) };
  return { total: 0, ids: [] };
}

// The engine's contract-violation codes (ActionDispatcher, IdeAnt) in plain words, with a
// next step that changes the outcome. v.path / v.glob come from the step that broke it.
const VIOLATIONS = {
  'bound-path-glob': (v) => ({
    why: `The agent tried to edit a file outside what this task may change${v.path ? `: ${v.path}` : ''}.`,
    fix: v.glob
      ? segments('This task may change only ', { code: v.glob }, '. Create ', v.path ? { code: v.path } : 'that file',
        ' yourself, or reword the goal so the work stays inside it, then run it again.')
      : 'Reword the goal so the work stays inside the files this task may change, then run it again.',
  }),
  'bound-path-traversal': (v) => ({ why: `The agent tried to reach a file outside the folder${v.path ? `: ${v.path}` : ''}.`, fix: 'Run it again. If it happens again, reword the goal.' }),
  'bound-path-rooted': (v) => ({ why: `The agent used a full path instead of one inside the folder${v.path ? `: ${v.path}` : ''}.`, fix: 'Run it again. If it happens again, reword the goal.' }),
  'bound-path': () => ({ why: 'The agent tried to edit a file without naming it.', fix: 'Run it again.' }),
  'protected-path': (v) => ({ why: `The agent tried to change a protected file${v.path ? `: ${v.path}` : ''}.`, fix: 'Tasks never change files like this one. Reword the goal so it leaves it alone, then run it again.' }),
  'forbidden-action': (v) => ({ why: `The agent tried something this task forbids${v.path ? `, on ${v.path}` : ''}.`, fix: 'Open Steps to see the rule it broke, reword the goal, then run it again.' }),
  'allowed-action': () => ({ why: "The agent tried an action this task doesn't allow.", fix: 'Run it again.' }),
  'bound-command': () => ({ why: 'The agent tried to run a command other than the one this task allows.', fix: 'Run it again.' }),
  'input-schema': () => ({ why: "The agent sent a step AQueen couldn't read.", fix: 'Run it again.' }),
  'unknown-tool': () => ({ why: "The agent asked for a tool that doesn't exist.", fix: 'Run it again.' }),
  // AB#883: a feature task refuses a few writes to frozen files, then stops.
  'repeated-refusals': () => ({ why: 'Stopped after repeated attempts to change frozen files.',
    fix: 'Existing tests and build settings stay as they are in a feature task. Reword the goal so the change goes in the code and in new test files, then run it again.' }),
};

// A failure the engine recorded as "contract violation: <code>": the plain sentence, and
// the raw code and step error kept for "Full error text". Null for anything else.
function violationCopy(state) {
  const handling = state.run.outcome && state.run.outcome.failureHandling;
  const details = handling && handling.verificationFailure ? String(handling.verificationFailure.details || '') : '';
  const match = /^contract violation: ([a-z-]+)$/.exec(details);
  const describe = match ? own(VIOLATIONS, match[1]) : null;
  if (!describe) return null;
  const step = [...(state.ledger || [])].reverse()
    .find((e) => e.verificationResult && e.verificationResult.details === details);
  const error = step && step.actualResult && step.actualResult.error ? String(step.actualResult.error) : '';
  const actions = Array.isArray(handling.lastActions) ? handling.lastActions : [];
  const last = actions.length ? actions[actions.length - 1] : null;
  const quoted = /'path' '([^']+)'/.exec(error);
  const glob = /does not match glob '([^']+)'/.exec(error);
  const path = quoted ? quoted[1] : (last && last.input && typeof last.input.path === 'string' ? last.input.path : '');
  return { ...describe({ path, glob: glob ? glob[1] : '' }), raw: error ? `${details}\n${error}` : details };
}

// A task the engine failed without an error text (verification failed, contract violated,
// a limit): the reason comes from its stop condition and the checks it failed.
function failedOutcomeCopy(state) {
  const { run } = state;
  const condition = stopCondition(run).toLowerCase();
  const checks = failedChecks(run, state.acceptance);
  const checksText = checks.ids.length
    ? `${checks.ids.length} of ${plural(checks.total, 'check')} failed: ${checks.ids.join(', ')}.` : '';
  const violation = violationCopy(state);
  if (violation) {
    return { why: violation.why, runAgain: 'primary',
      box: { cls: 'fail', icon: 'alert', title: checksText, err: null, fix: violation.fix, raw: violation.raw } };
  }
  const reason = stopReasonText(run);
  const handling = run.outcome && run.outcome.failureHandling;
  const verification = handling && handling.verificationFailure;
  const detail = verification && String(verification.status).toLowerCase() === 'fail' && verification.details ? String(verification.details) : '';
  let why;
  if ((condition === 'verificationfailed' || !reason) && checksText) why = checksText;
  else if (reason) why = sentence(capitalize(reason));
  else why = 'It failed before it could finish.';
  const title = why === checksText ? '' : checksText;
  const box = title || detail
    ? { cls: 'fail', icon: 'alert', title, err: detail || null, fix: 'Open Steps to see what it tried, then run it again.' }
    : null;
  return { why, runAgain: 'primary', box };
}

const FAILURE_LABELS = {
  verificationfailed: 'checks failed',
  contractviolated: 'contract violated',
  maxstepsexceeded: 'step limit',
  timeoutexceeded: 'time limit',
  tokenbudgetexceeded: 'token limit',
  costbudgetexceeded: 'cost limit',
  modelerror: 'model error',
  awaitinginputtimedout: 'no answer in time',
  stuck: 'kept repeating',
};

// The short outcome-column label of a failed task.
function failureLabel(run) {
  const error = String(run.error || '');
  if (!error) {
    const condition = stopCondition(run).toLowerCase().replace(/[_-]/g, '');
    if (own(FAILURE_LABELS, condition)) return own(FAILURE_LABELS, condition);
    const checks = failedChecks(run, acceptanceFor(run));
    return checks.ids.length ? 'checks failed' : 'failed';
  }
  if (COMPILE_REFUSED.test(error)) return 'not started';
  if (/Required secret '/.test(error)) return 'secret missing';
  if (/error_max_turns|claude CLI/i.test(error)) return 'CLI error';
  if (/HttpClient\.Timeout/i.test(error)) return 'model timed out';
  if (/actively refused|connection refused|No connection could be made|ECONNREFUSED/i.test(error)) return 'model server down';
  return 'error';
}

function interruptedCopy(run) {
  const error = String(run.error || '');
  if (/^Ledger failed verification/.test(error)) {
    return { why: 'A restart stopped it, and its step log failed its integrity check.', runAgain: 'primary',
      box: { cls: '', icon: 'restart', title: '', fix: 'Run it again to start over.' } };
  }
  if (/^Outcome not backed by ledger/.test(error)) {
    return { why: 'A restart stopped it, and its result had no step log to back it.', runAgain: 'primary',
      box: { cls: '', icon: 'restart', title: '', fix: 'Run it again to start over.' } };
  }
  return { why: 'A restart stopped it, and it could not be picked back up.', runAgain: 'primary',
    box: { cls: '', icon: 'restart', title: 'Interrupted by a restart (not resumable).',
      fix: 'Files it edited before the restart stay in the folder. Run it again to start over.' } };
}

function checksPassedText(total) {
  if (total === 1) return 'The check passed';
  if (total === 2) return 'Both checks passed';
  return total ? `All ${total} checks passed` : 'The checks passed';
}

// The header's one reason sentence (never repeating the badge word), its optional reason
// box, and whether "Run again" is the primary or secondary action. Finished tasks only.
function explain(state) {
  const { run, acceptance } = state;
  const key = statusKey(run);
  const l1 = acceptance && acceptance.gateL1;
  const l2 = acceptance && acceptance.gateL2;
  const scored = Boolean(l2) && typeof l2.score === 'number';
  const score = scored ? l2.score.toFixed(2) : '';
  const bar = l2 ? Number(l2.threshold).toFixed(2) : '';
  // AB#875: a feature run that built and passed but did not prove its change per test.
  const unproven = (key === 'failed' || key === 'rejected') && isFeatureRun(run) ? unprovenReason(state.proof) : null;
  if (unproven) {
    const judged = scored ? ` The judges scored ${score} (needs ${bar}).` : '';
    // AB#890: a coverage reason ("coverage: ...", "coverage unavailable: ...") is not about the red half.
    const verdict = unproven.startsWith('coverage') ? `built, tests pass, ${unproven}` : `built, tests pass, red half unavailable: ${unproven}`;
    return { why: `${sentence(capitalize(verdict))}${judged}`, runAgain: 'primary',
      box: { cls: '', icon: 'info', title: 'Not accepted: the new tests do not show the change yet.',
        fix: 'Check the changes. You can still keep them by hand.' } };
  }
  switch (key) {
    case 'accepted':
      return { why: scored ? `${checksPassedText(l1 ? l1.criteriaTotal : 0)} and the judges scored ${score} (needs ${bar}).` : `${checksPassedText(l1 ? l1.criteriaTotal : 0)}.`, runAgain: 'secondary' };
    case 'nochange':
      return { why: 'Not accepted: it changed no files.', runAgain: 'secondary',
        box: { cls: '', icon: 'info', title: `${checksPassedText(l1 ? l1.criteriaTotal : 0)} without an edit, so there was nothing to accept.`,
          fix: 'If the folder already does what you asked, there is nothing to do. Otherwise, reword the goal and run it again.' } };
    case 'review':
      return { why: 'The judges could not settle it. Check the changes before you keep them.', runAgain: 'secondary' };
    case 'rejected': {
      if (l1 && String(l1.status) !== 'pass') {
        return { why: `${l1.criteriaTotal - l1.criteriaPassed} of ${l1.criteriaTotal} checks failed.`, runAgain: 'primary' };
      }
      // AB#876: a judged (prose-only) criterion under the bar rejected it; name it plainly.
      const unmet = l2 && Array.isArray(l2.criteria) ? l2.criteria.find((c) => !c.met) : null;
      if (unmet) {
        const contracted = state.contract && Array.isArray(state.contract.criteria) ? state.contract.criteria : [];
        const name = (contracted.find((c) => c.id === unmet.criterionId) || {}).description || unmet.criterionId;
        return { why: `Judged not met: ${name}. The judges scored it ${Number(unmet.score).toFixed(2)}; it needs ${bar}.`, runAgain: 'primary' };
      }
      const notes = run.outcome && run.outcome.criticNotes ? String(run.outcome.criticNotes) : '';
      const first = notes.split(/(?<=\.)\s/)[0];
      return { why: scored ? `The judges scored ${score}; it needs ${bar}.` : 'The change did not meet the bar.', runAgain: 'primary',
        box: first ? { cls: '', icon: 'info', title: 'Critic says', fix: codeSegments(first), critic: true } : null };
    }
    case 'succeeded': {
      if (!isBaseline(run) && lateArtifactsPending(state).acceptance) return { why: 'Checking the verdict…', runAgain: null };
      const checks = checkSummary(state);
      return { why: checks.judged ? `${checks.passed} of ${checks.total} checks passed. Not judged.` : 'Not judged.', runAgain: 'secondary' };
    }
    case 'failed':
      return run.error ? compileRefusalCopy(state) || failedCopy(run.error) : failedOutcomeCopy(state);
    case 'interrupted':
      return interruptedCopy(run);
    default:
      return stoppedCopy(state);
  }
}

function stoppedCopy(state) {
  const { run } = state;
  const at = clock(run.completedAt);
  if (stoppedByOwner(run)) {
    if (stoppedBeforeStart(run, true) && stepsRan(state) === 0) {
      return { why: `${sentence(`Removed from the queue by you at ${at}`)} It never started.`, runAgain: 'secondary' };
    }
    const took = tookMs(run, state.ledger);
    return { why: sentence(`Stopped by you at ${at}${took !== null ? ` after ${dur(took)}` : ''}`), runAgain: 'secondary' };
  }
  const reason = stopReasonText(run);
  if (!reason) return { why: `It stopped at ${at} before it could finish.`, runAgain: 'primary' };
  // AB#905: the question never reached the owner; it is answered by editing the goal.
  if (run.error === 'clarify_undeliverable' && run.undeliveredQuestion) {
    return { why: `${capitalize(reason)}.`, runAgain: 'secondary', editGoal: true, followUp: false,
      box: { cls: '', icon: 'question', title: 'Its question:',
        question: String(run.undeliveredQuestion), fix: 'Edit the goal to answer it, then start again.' } };
  }
  const limit = timeLimitMs(state.contract);
  const extra = /^timeout/i.test(stopCondition(run)) && Number.isFinite(limit) ? ` (limit ${limitDur(limit)})` : '';
  return { why: `${capitalize(reason)}${extra}.`, runAgain: 'primary' };
}

// Backtick spans of free text (critic notes) as code segments.
function codeSegments(text) {
  return String(text || '').split('`').map((part, i) => (i % 2 ? { code: part } : part)).filter((p) => p !== '');
}

// The short outcome column of a finished row.
function outcomeText(run) {
  const key = statusKey(run);
  if (key === 'queued') return 'in queue';
  if (key === 'resuming') return 'waiting to resume';
  if (key === 'running' || key === 'waiting') return `${dur(workingMs(run))} elapsed`;
  if (key === 'stopped') {
    if (stoppedByOwner(run)) return stoppedBeforeStart(run, app.finalProgressFetched.has(run.runId)) ? 'removed from queue' : 'by you';
    return stopReasonText(run);
  }
  if (key === 'nochange') return 'changed no files';
  if (key === 'interrupted') return 'by a restart';
  if (key === 'failed') return failureLabel(run);
  const checks = outcomeChecks(run);
  return checks ? `${checks.passed}/${checks.total} checks` : '';
}

// API errors for the two dialogs, in plain text and aimed at the field at fault.
function friendlyApiError(err) {
  const message = String(err && err.message ? err.message : '');
  const quoted = /"([^"]+)"/.exec(message);
  const code = err && err.code;
  if (code === 'ERRRUN002') {
    return { field: 'folder', text: /required/i.test(message) ? 'Choose a folder.' : "This folder doesn't exist." };
  }
  if (code === 'ERRRUN004') return { field: 'folder', text: outsideRootsText(message) };
  // AB#829: not a .NET project; the server's reason names what the folder holds instead.
  if (code === 'ERRRUN031') return { field: 'folder', text: message };
  const busy = /has (\d+) pending or running task\(s\); its folder cannot change/.exec(message);
  if (busy) {
    const n = Number(busy[1]);
    return { field: 'folder', text: `This project has ${plural(n, 'task')} running. Its folder can change once ${n === 1 ? 'it finishes' : 'they finish'}.` };
  }
  if (code === 'ERRPRJ409' || (err && err.status === 409)) {
    if (/already used by project/i.test(message)) {
      return { field: 'folder', text: `This folder is already used by project ${quoted ? quoted[1] : 'another project'}.` };
    }
    return { field: 'name', text: `A project named ${quoted ? quoted[1] : 'like this'} already exists.` };
  }
  if (code === 'ERRPRJ001') {
    const max = /at most (\d+)/.exec(message);
    if (/^name and workingDir are required/i.test(message)) return { field: 'general', text: 'Give the project a name and a folder.' };
    if (/^name must not contain/i.test(message)) return { field: 'name', text: "The name has characters that can't be used." };
    if (/^name /i.test(message)) return { field: 'name', text: `Use a name of up to ${max ? max[1] : 'a few hundred'} characters.` };
    if (/^channelId must be at most/i.test(message)) return { field: 'channel', text: `Use a Telegram chat id of up to ${max ? max[1] : 'a few hundred'} characters.` };
    if (/^channelId/i.test(message)) return { field: 'channel', text: "The Telegram chat id has characters that can't be used." };
    if (/^defaultRunMode/i.test(message)) return { field: 'general', text: 'Pick Governed or Baseline.' };
    if (/^defaultRiskHint/i.test(message)) return { field: 'general', text: 'Pick a risk hint: none, low, medium or high.' };
    if (/^workingDir must be at most/i.test(message)) return { field: 'folder', text: 'This folder path is too long.' };
    if (/absolute path/i.test(message)) return { field: 'folder', text: 'Use a full folder path, like D:\\Git\\my-project.' };
    if (/network paths/i.test(message)) return { field: 'folder', text: "Network folders aren't supported. Use a folder on this computer." };
  }
  if (code === 'ERRRUN005') return { field: 'general', text: 'Pick Governed or Baseline.' };
  return { field: 'general', text: capitalize(message.replace(/workingDir/g, 'folder')) || 'Something went wrong.' };
}

function actorIdFor(stageInfo, run) {
  if (!stageInfo || !stageInfo.actor) return null;
  if (stageInfo.actor === 'ant') return isBaseline(run) ? 'baseline-ant' : 'ide-ant';
  return stageInfo.actor;
}

function actorName(actorId) {
  return own(ACTORS, actorId) ? own(ACTORS, actorId).name : actorId;
}

// The live stage of an active task: RunMessage.currentPhase when the server sends it,
// else the last /progress we saw. Null when queued, finished, or unknown.
function currentStage(run, progress) {
  if (!isActive(run) || run.status === 'pending') return null;
  if (run.currentPhase && own(STAGES, run.currentPhase)) return run.currentPhase;
  const fromProgress = progress && progress.phase;
  return fromProgress && own(STAGES, fromProgress) ? fromProgress : null;
}

function phaseLabel(key) {
  const phase = PHASES.find((p) => p.key === key);
  return phase ? phase.label : '';
}

// ---------- model chip ----------

function modelInfo(provider, host, location) {
  const known = own(PROVIDERS, String(provider || '').toLowerCase());
  const loc = location || (known ? known.loc : (host ? 'remote' : ''));
  return { label: known ? known.label : (provider || ''), loc };
}

function modelChip(m, compact) {
  if (!m || !m.modelId) return null;
  const { label, loc } = modelInfo(m.provider, m.host, m.location);
  let where = '';
  if (loc === 'local') where = compact || !m.host ? 'this computer' : `this computer, ${m.host}`;
  else if (loc === 'cloud') where = 'cloud';
  else if (loc) where = m.host || 'remote';
  if (!label && !loc) {
    return h('span', { class: 'model', title: `${m.modelId} (recorded before AQueen tracked where models run)` },
      icon('server'), h('span', { class: 'mid' }, m.modelId), h('span', { class: 'where' }, '· where it ran was not recorded'));
  }
  const tip = `${m.modelId}${label ? ` via ${label}` : ''}${m.host ? ` at ${m.host}` : ''}${loc ? ` (${loc})` : ''}`;
  return h('span', { class: 'model', title: tip },
    icon(loc === 'local' ? 'computer' : loc === 'cloud' ? 'cloud' : 'server'),
    h('span', { class: 'mid' }, m.modelId),
    label ? h('span', { class: 'prov' }, label) : null,
    // Non-breaking spaces keep "· this computer, host" together on one line.
    where ? h('span', { class: 'where' }, `· ${where}`.replace(/ /g, '\u00a0')) : null);
}

function agentModel(agent) {
  if (!agent) return null;
  if (agent.lastModelId) return { modelId: agent.lastModelId, provider: agent.lastProvider, host: agent.lastHost };
  // models[] is ordered most-called first (AB#822).
  const models = Array.isArray(agent.models) ? agent.models : [];
  return models.length ? models[0] : null;
}

function fig(value, small, label, tone) {
  return h('div', { class: `fig${tone ? ` c-${tone}` : ''}` },
    h('div', { class: 'v num' }, value, small ? h('small', {}, small) : null),
    h('div', { class: 'l' }, label));
}

function copyButton(text, label, announceText) {
  const button = h('button', { class: 'copy-btn', type: 'button', title: text }, icon('copy'), label);
  button.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(text);
      button.dataset.copied = '';
      announce(announceText || `Copied ${label.toLowerCase()}`);
      setTimeout(() => { delete button.dataset.copied; }, 1500);
    } catch {
      announce('Copy failed');
    }
  });
  return button;
}

function emptyState(iconName, title, text, action) {
  return h('div', { class: 'empty' }, h('div', { class: 'ill' }, icon(iconName)), h('strong', {}, title), text ? h('p', {}, text) : null, action || null);
}

function reasonBox(box) {
  return h('div', { class: `reason${box.cls ? ` ${box.cls}` : ''}` }, icon(box.icon),
    box.title ? h('p', { class: 't' }, box.title) : null,
    box.question ? h('blockquote', { class: 'question' }, box.question) : null,
    box.err ? h('p', { class: 'err' }, renderSegments(box.err)) : null,
    box.fix ? h('p', { class: 'fix' }, box.critic ? null : h('span', { class: 'lbl' }, 'What to do: '), renderSegments(box.fix)) : null,
    box.proposed ? h('div', { class: 'proposed' }, h('p', { class: 'lbl' }, 'What AQueen proposed'),
      h('ul', {}, box.proposed.map((c) => h('li', {}, c.text, c.command ? [c.text ? ' · runs ' : 'Runs ', h('code', {}, c.command)] : null)))) : null,
    box.raw ? h('details', {}, h('summary', {}, box.rawLabel || 'Full error text'), h('pre', { class: 'pre' }, box.raw),
      copyButton(box.raw, 'Copy error', 'Copied error')) : null);
}

// Critic / Grader notes: backtick spans become <code> text nodes.
function codeText(text) {
  return String(text || '').split('`').map((part, i) => (i % 2 ? h('code', {}, part) : part));
}

// ---------- API ----------

// AB#862: the host writes its API token into this page (loopback requests only). Every
// request goes through api(), the one fetch call, which sends it; options.headers add to
// the JSON headers but cannot drop the token.
const API_TOKEN = document.querySelector('meta[name="aqueen-api-token"]')?.content || '';

// A request with no answer in timeoutMs (default FETCH_TIMEOUT_MS) is aborted. Like a
// network failure it throws an error without a status: callers leave both to the
// connection banner.
async function api(path, options = {}) {
  const { timeoutMs = FETCH_TIMEOUT_MS, headers, ...rest } = options;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  let response;
  let body;
  try {
    response = await fetch(path, {
      cache: 'no-store',
      ...rest,
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
        ...headers,
        ...(API_TOKEN ? { Authorization: `Bearer ${API_TOKEN}` } : {}),
      },
      signal: controller.signal,
    });
    body = response.status === 204 ? '' : await response.text();
  } catch (err) {
    if (!controller.signal.aborted) throw err;
    const timeout = new Error(`AQueen did not answer within ${timeoutMs / 1000} seconds.`);
    timeout.timeout = true;
    throw timeout;
  } finally {
    clearTimeout(timer);
  }
  let data = null;
  if (body) {
    try { data = JSON.parse(body); } catch { data = null; }
  }
  if (!response.ok) {
    const refused = response.status === 401
      ? "AQueen did not accept this page's access token. Reload the page from http://localhost."
      : '';
    const error = new Error(refused || errorMessage(data) || `${response.status} ${response.statusText}`);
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
  progressById: new Map(), // last known /progress per task (never cleared by a 204)
  agentsById: new Map(), // /agents rollup per task shown on Now (cost + current model)
  agentsCheckedAt: 0,
  contractById: new Map(), // sealed contracts for Now cards (cost budget); immutable once read
  cancelRequested: new Map(), // task id → when the owner asked to stop it (until it reaches terminal)
  answers: new Map(), // task id → { text, at } of the answer sent from this page, echoed until the task ends
  acceptanceById: new Map(), // finished succeeded task → the judges' decision (null = none recorded)
  acceptanceTriedAt: new Map(), // fresh finished task → when its /acceptance was last asked
  waitEndedAt: new Map(), // task id → when its wait for the owner ended (seen here)
  projectsLoaded: false,
  view: 'now', // 'now' (board) or 'all' (every task)
  allFilter: 'all',
  allProject: '',
  allQuery: '',
  allLimit: ALL_PAGE,
  allScroll: 0, // window scroll of All tasks when a task was opened from it
  failedPolls: 0, // consecutive failed list polls
  offlineSince: null, // set once OFFLINE_AFTER_FAILS polls in a row failed
  lastOkAt: Date.now(), // last successful list poll: live figures freeze here while offline
  backOnlineUntil: 0,
  reconnected: false, // the banner window follows a lost connection (not only a restart)
  hostStartedAt: 0, // the server's start time as last read from /api/system/model
  restartedAt: null, // set while the banner reports a server restart
  driveStartById: new Map(), // first progress.history mark per task = start of its current drive
  finalProgressFetched: new Set(), // finished tasks whose progress was read once for "took"
  waitingIds: null, // tasks parked on a question at the last list poll (null before the first)
  limits: null, // /api/system/limits as last read, for the New task dialog
  limitsAt: 0,
  dirtyCheck: { projectId: null, value: null }, // the dialog's uncommitted-changes check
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
  return [...runs].sort((a, b) => sortTime(b) - sortTime(a));
}

function agentsTotals(runId) {
  if (detail && detail.runId === runId && detail.agents) return detail.agents.totals || null;
  const agents = app.agentsById.get(runId);
  return agents ? agents.totals || null : null;
}

function loadSession() {
  try {
    const saved = JSON.parse(sessionStorage.getItem(SESSION_KEY) || '{}');
    Object.entries(saved.stops || {}).forEach(([id, at]) => { if (Number.isFinite(at)) app.cancelRequested.set(id, at); });
    Object.entries(saved.answers || {}).forEach(([id, value]) => {
      if (typeof value === 'string') app.answers.set(id, { text: value, at: 0 });
      else if (value && typeof value.text === 'string') app.answers.set(id, { text: value.text, at: Number(value.at) || 0 });
    });
  } catch {
    // Storage unavailable: these are per-tab conveniences only.
  }
}

function saveSession() {
  try {
    sessionStorage.setItem(SESSION_KEY, JSON.stringify({
      stops: Object.fromEntries(app.cancelRequested), answers: Object.fromEntries(app.answers),
    }));
  } catch {
    // Storage unavailable or full: keep going without persistence.
  }
}

// Stop requests and answer echoes only matter while the task is active.
function pruneSession() {
  let changed = false;
  [app.cancelRequested, app.answers].forEach((map) => {
    [...map.keys()].forEach((id) => {
      const run = app.runs.find((r) => r.runId === id);
      if (!run || isActive(run)) return;
      // The open task page holds its own copy of the run: keep its stop echo until that
      // copy is final too, else the page briefly shows a live task with a Stop button.
      if (detail && detail.runId === id && detail.run && isActive(detail.run)) {
        scheduleDetail(0);
        return;
      }
      map.delete(id);
      changed = true;
    });
  });
  if (changed) saveSession();
}

// ---------- routing (hash: #project=<id>&task=<ULID>&tab=<tab>) ----------

const TABS = ['overview', 'steps', 'changes', 'verdict'];

function parseHash() {
  const raw = (location.hash || '').replace(/^#\/?/, '');
  const legacy = /^runs\/(.+)$/.exec(raw);
  const params = new URLSearchParams(legacy ? `task=${legacy[1]}` : raw);
  const task = params.get('task') || params.get('run');
  const tab = params.get('tab');
  const status = params.get('status');
  return {
    project: params.get('project') || null,
    task: task || null,
    tab: TABS.includes(tab) ? tab : 'overview',
    view: params.get('view') === 'all' ? 'all' : 'now',
    q: (params.get('q') || '').slice(0, 200),
    status: ALL_FILTERS.some((f) => f[0] === status) ? status : 'all',
  };
}

// All tasks keeps its search, result filter and project in the hash:
// #view=all&q=<text>&status=<filter>&project=<id>.
function hashFor({ project, task, tab, view, q, status }) {
  const params = new URLSearchParams();
  if (view === 'all' && !task) {
    params.set('view', 'all');
    if (q) params.set('q', q);
    if (status && status !== 'all') params.set('status', status);
  }
  if (project) params.set('project', project);
  if (task) params.set('task', task);
  if (task && tab && tab !== 'overview') params.set('tab', tab);
  const text = params.toString();
  return text ? `#${text}` : '#';
}

function navigate(target) {
  const hash = hashFor(target);
  if (location.hash === hash || (hash === '#' && !location.hash)) applyRoute();
  else location.hash = hash;
}

function allHash() {
  return hashFor({ view: 'all', q: app.allQuery, status: app.allFilter, project: app.allProject });
}

function applyRoute() {
  const route = parseHash();
  const badId = route.task && !TASK_ID.test(route.task);
  const taskId = badId ? null : route.task;
  const changedTask = taskId !== app.taskId;
  const enteringAll = route.view === 'all' && !taskId && app.view !== 'all';
  // Opening a task from All tasks and coming back keeps the place and the Load-more depth.
  if (taskId && !app.taskId && app.view === 'all') app.allScroll = window.scrollY;
  const returningToAll = !taskId && Boolean(app.taskId) && app.view === 'all' && route.view === 'all';
  app.view = taskId ? app.view : route.view;
  if (route.view === 'all' && !taskId) {
    // The hash is the All tasks state (kept current with replaceState), so a reload or
    // Back restores the search, the result filter and the project.
    app.allQuery = route.q;
    app.allFilter = route.status;
    app.allProject = route.project || '';
    if (enteringAll) app.allLimit = ALL_PAGE;
    app.scope = null;
  } else {
    app.scope = route.project;
    if (!taskId) app.view = 'now';
  }
  app.tab = route.tab;
  if (changedTask) selectTask(taskId);
  showError($('route-error'), badId ? 'That link does not point to a task, so you are on Now instead.' : '');
  if ($('all-search').value !== app.allQuery) $('all-search').value = app.allQuery;
  renderAll();
  if (narrowLayout.matches) setDrawer(false);
  if ((changedTask || enteringAll) && routedOnce) $('main').focus({ preventScroll: true });
  if (returningToAll) requestAnimationFrame(() => window.scrollTo(0, app.allScroll));
  else if (enteringAll && routedOnce) window.scrollTo(0, 0);
  revealCurrentRow();
  routedOnce = true;
}

// Keeps the sidebar where the owner left it; scrolls only when the current row is out of view.
function revealCurrentRow() {
  const side = $('sidebar');
  const row = side.querySelector('.task-row[aria-current="page"]');
  if (!row) return;
  const top = row.offsetTop - side.offsetTop;
  if (top < side.scrollTop) side.scrollTop = top;
  else if (top + row.offsetHeight > side.scrollTop + side.clientHeight) side.scrollTop = top + row.offsetHeight - side.clientHeight;
}

let routedOnce = false;

// ---------- list + projects + model polling ----------

let listBusy = false;

async function refreshList() {
  if (document.hidden || listBusy) return;
  listBusy = true;
  try {
    const now = Date.now();
    const jobs = [refreshRuns()];
    const projectsDue = app.projectsSupported === false ? MODEL_POLL_MS : PROJECTS_POLL_MS;
    if (now - app.projectsCheckedAt >= projectsDue) jobs.push(refreshProjects());
    if (now - app.modelCheckedAt >= MODEL_POLL_MS) jobs.push(refreshSystemModel());
    await Promise.all(jobs);
    await refreshSideData();
    renderAll();
  } finally {
    listBusy = false;
  }
}

let runsSeq = 0;
let runsApplied = 0;

async function refreshRuns() {
  const seq = ++runsSeq;
  try {
    const { data } = await getOnce('/api/runs');
    if (seq < runsApplied) return; // an older response that arrived after a newer one
    runsApplied = seq;
    showError($('list-error'), '');
    app.runs = Array.isArray(data) ? data : [];
    app.runsLoaded = true;
    connectionOk();
    pruneSession();
    announceNewQuestions();
  } catch (err) {
    // A network failure or a timeout is the connection banner's job. An HTTP error is an
    // answer: the server is up, so it is shown here and the banner stays down.
    if (err.status) connectionOk(false);
    else connectionFailed();
    let text = '';
    if (err.status >= 500) text = `Server error (${err.status}): couldn't load tasks. Retrying every ${LIST_POLL_MS / 1000} seconds…`;
    else if (err.status) text = `Couldn't load tasks: ${err.message}`;
    showError($('list-error'), text);
  }
}

// ---------- connection ----------

// fresh: the list was read. An HTTP error answers too, but leaves the list as it was.
function connectionOk(fresh = true) {
  app.failedPolls = 0;
  if (fresh) app.lastOkAt = Date.now();
  if (!app.offlineSince) return;
  app.offlineSince = null;
  app.reconnected = true;
  app.restartedAt = null;
  app.backOnlineUntil = Date.now() + BACK_ONLINE_MS;
  announce('Back online');
  setTimeout(renderConnection, BACK_ONLINE_MS + 50);
  // The host start time tells a server restart from a dropped connection.
  refreshSystemModel().then(renderConnection);
}

// AB#839: a host start other than the one seen before means the server restarted.
function noteHostStart(value) {
  const started = toMs(value);
  if (Number.isNaN(started)) return;
  if (app.hostStartedAt && started !== app.hostStartedAt) {
    app.restartedAt = started;
    app.backOnlineUntil = Math.max(app.backOnlineUntil, Date.now() + RESTART_NOTE_MS);
    announce(`Server restarted at ${clock(started)}`);
    setTimeout(renderConnection, RESTART_NOTE_MS + 50);
  }
  app.hostStartedAt = started;
}

function connectionFailed() {
  app.failedPolls += 1;
  if (app.failedPolls < OFFLINE_AFTER_FAILS || app.offlineSince) return;
  app.offlineSince = Date.now();
  announce('Connection lost');
}

function renderConnection() {
  const node = $('conn');
  const offline = Boolean(app.offlineSince);
  const backOnline = !offline && app.backOnlineUntil > Date.now();
  document.body.classList.toggle('is-offline', offline);
  setHidden(node, !offline && !backOnline);
  if (offline) {
    renderInto(node, `off:${app.lastOkAt}`, () => h('div', { class: 'conn' }, icon('offline'),
      h('span', {}, h('b', {}, 'Lost connection to AQueen'),
        ` ${sentence(`at ${clock(app.lastOkAt)}`)} Times and statuses below are as of then. Retrying every ${LIST_POLL_MS / 1000} seconds…`),
      h('span', { class: 'spacer' }),
      h('button', { class: 'btn btn-secondary btn-sm', type: 'button', onclick: () => refreshList() }, icon('retry'), 'Retry now')));
  } else if (backOnline) {
    const restart = app.restartedAt ? sentence(`Server restarted at ${clock(app.restartedAt)}`) : '';
    renderInto(node, `ok:${app.reconnected}:${restart}`, () => h('div', { class: 'conn ok' }, icon(restart ? 'restart' : 'check'),
      h('span', {}, app.reconnected ? [h('b', {}, 'Back online.'), restart ? ` ${restart}` : ''] : h('b', {}, restart))));
  } else {
    app.reconnected = false;
    app.restartedAt = null;
  }
}

function announceNewQuestions() {
  const waiting = app.runs.filter(awaitingInput);
  const ids = new Set(waiting.map((r) => r.runId));
  if (app.waitingIds) {
    // A wait that ended restarts the "no new activity" clock: the agent works again from here.
    app.waitingIds.forEach((id) => { if (!ids.has(id)) app.waitEndedAt.set(id, Date.now()); });
    const fresh = waiting.find((r) => !app.waitingIds.has(r.runId));
    if (fresh) {
      const where = runProjectName(fresh);
      announce(`Ant asks you a question${where ? ` in ${where}` : ''}.`);
    }
  }
  app.waitingIds = ids;
}

async function refreshProjects() {
  app.projectsCheckedAt = Date.now();
  try {
    // Archived projects too: their tasks keep their name, and All tasks can filter by them.
    const { data } = await getOnce('/api/projects?includeArchived=true');
    app.projectsSupported = true;
    app.projectsLoaded = true;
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
    if (data) noteHostStart(data.hostStartedAt);
  } catch (err) {
    if (err.status === 404) app.systemModel = null;
  }
}

// Side data for the Now board and the All tasks list: the progress of each running
// task (its stage when the server does not send currentPhase, and the start of its
// current drive for elapsed time), the agents rollup (cost + model) and cost budget of
// the active tasks on screen, plus the final cost and drive start of the finished
// tasks on screen (fetched once — they never change).
async function refreshSideData() {
  const active = app.runs.filter(isActive);
  const activeIds = new Set(active.map((r) => r.runId));
  [...app.progressById.keys()].forEach((id) => { if (!activeIds.has(id) && id !== app.taskId) app.progressById.delete(id); });

  const jobs = [];
  active.forEach((run) => {
    // The sealed contract never changes: read it once per running task, in every view.
    if (run.status === 'running' && !app.contractById.has(run.runId)) {
      jobs.push(async () => {
        const { status, data } = await getOnce(runPath(run.runId, '/contract'));
        if (status === 200 && data && !data.refused) app.contractById.set(run.runId, data);
      });
    }
    if (run.status !== 'running' || run.runId === app.taskId) return;
    // /api/runs carries currentPhase: re-read progress only when the phase moves on or
    // a wait for the owner starts or ends (the wait is recorded in progress).
    const known = app.progressById.get(run.runId);
    const waitKnown = Boolean(known && known.awaitingAnswerSince) === awaitingInput(run);
    if (run.currentPhase && known && known.phase === run.currentPhase && waitKnown) return;
    jobs.push(async () => {
      const { status, data } = await getOnce(runPath(run.runId, '/progress'));
      if (status === 200 && data) {
        app.progressById.set(run.runId, data);
        noteProgress(run.runId, data);
      }
    });
  });

  if (!app.taskId) {
    const onAll = app.view === 'all';
    const shown = onAll ? allVisible().slice(0, app.allLimit) : null;
    const activeShown = onAll ? shown.filter(isActive) : scopedRuns().filter(isActive);
    const finishedShown = onAll ? shown.filter((r) => !isActive(r))
      : sortRecent(scopedRuns().filter((r) => !isLive(r))).slice(0, NOW_FINISHED_MAX);
    const agentsDue = Date.now() - app.agentsCheckedAt >= NOW_COST_POLL_MS;
    if (agentsDue) app.agentsCheckedAt = Date.now();
    activeShown.forEach((run) => {
      if (agentsDue) {
        jobs.push(async () => {
          const { status, data } = await getOnce(runPath(run.runId, '/agents'));
          if (status === 200 && data) app.agentsById.set(run.runId, data);
        });
      }
    });
    // Each finished row's side data is read once: the attempt is recorded in a finally, so
    // a failing endpoint is not asked again on every poll.
    finishedShown.forEach((run) => {
      const known = app.agentsById.get(run.runId);
      if (!(known && known.final)) {
        jobs.push(async () => {
          let rollup = { totals: null };
          try {
            const { status, data } = await getOnce(runPath(run.runId, '/agents'));
            if (status === 200 && data) rollup = data;
          } finally {
            app.agentsById.set(run.runId, { ...rollup, final: true });
          }
        });
      }
      // A row reads its progress only to tell "removed from the queue" from "stopped by you".
      if (stoppedByOwner(run) && !app.finalProgressFetched.has(run.runId)) {
        jobs.push(async () => {
          try {
            const { status, data } = await getOnce(runPath(run.runId, '/progress'));
            if (status === 200 && data) noteProgress(run.runId, data);
          } finally {
            app.finalProgressFetched.add(run.runId);
          }
        });
      }
    });
  }
  // The judges' decision for finished succeeded tasks the lists show, read once each:
  // a task can succeed mechanically and still not be accepted.
  const listed = new Map();
  if (!app.taskId && app.view !== 'all') sortRecent(scopedRuns().filter((r) => !isActive(r))).slice(0, NOW_FINISHED_MAX).forEach((r) => listed.set(r.runId, r));
  if (!app.taskId && app.view === 'all') allVisible().slice(0, app.allLimit).forEach((r) => listed.set(r.runId, r));
  listed.forEach((run) => {
    if (run.status !== 'succeeded' || isBaseline(run) || run.verdict || app.acceptanceById.has(run.runId)) return;
    const triedAt = app.acceptanceTriedAt.get(run.runId);
    if (triedAt && Date.now() - triedAt < FINAL_AFTER_MS) return;
    jobs.push(async () => {
      try {
        const { status, data } = await getOnce(runPath(run.runId, '/acceptance'));
        if (status === 200 && data) app.acceptanceById.set(run.runId, data);
      } finally {
        // A task that finished a while ago has written everything it will: one try.
        // A fresh one may still be writing its decision, so it is asked again later.
        if (!app.acceptanceById.has(run.runId)) {
          if (Date.now() - toMs(run.completedAt) > FINAL_AFTER_MS) app.acceptanceById.set(run.runId, null);
          else app.acceptanceTriedAt.set(run.runId, Date.now());
        }
      }
    });
  });
  await runLimited(jobs, SIDE_REQUEST_CONCURRENCY);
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

// ---------- top bar: default model ----------

function renderSystemModel() {
  const m = app.systemModel;
  const top = $('system-model');
  const side = $('side-model');
  setHidden(top, !m);
  setHidden(side, !m);
  if (!m) return;
  const sig = JSON.stringify(m);
  const tip = [];
  if (m.fallback && m.fallback.modelId) {
    const f = m.fallback;
    tip.push(`Fallback: ${f.modelId}${f.provider ? ` via ${modelInfo(f.provider).label}` : ''}${f.host ? ` at ${f.host}` : ''}`);
  }
  if (m.escalation && m.escalation.enabled) {
    tip.push(`Escalation: ${[m.escalation.modelId, modelInfo(m.escalation.provider).label].filter(Boolean).join(' via ')}`);
  }
  renderInto(top, sig, () => [h('span', { class: 'lbl' }, 'Default model (current setting)'), modelChip(m, true)]);
  setAttr(top, 'title', tip.length ? tip.join('\n') : null);
  renderInto(side, sig, () => [h('span', { class: 'lbl' }, 'Default model (current setting)'), h('div', {}, modelChip(m, false))]);
}

// ---------- sidebar: projects ----------

function renderProjects() {
  const supported = app.projectsSupported === true;
  setHidden($('new-project-button'), !supported);
  setHidden($('projects-section'), !supported);
  const live = app.runs.filter(isLive);
  const views = [
    { key: '~now', name: 'Now', active: live.length, waiting: live.filter(awaitingInput).length, home: true },
    { key: '~all', name: 'All tasks', active: 0, waiting: 0, all: true, total: app.runsLoaded ? app.runs.length : null },
  ];
  syncList($('view-list'), views, (p) => p.key, createProjectItem, updateProjectItem);
  const items = [];
  if (supported) {
    const runsKnowProjects = app.runs.some((r) => r.projectId);
    visibleProjects().forEach((p) => {
      const mine = live.filter((r) => r.projectId === p.projectId);
      items.push({
        ...p,
        key: p.projectId,
        active: runsKnowProjects ? mine.length : Number(p.activeTaskCount) || 0,
        waiting: mine.filter(awaitingInput).length,
      });
    });
  }
  syncList($('project-list'), items, (p) => p.key, createProjectItem, updateProjectItem);
}

function createProjectItem() {
  const link = h('a', { class: 'proj-link' });
  const name = h('span', { class: 'name' });
  const counts = h('span', { class: 'counts' });
  link.append(name, counts);
  link.addEventListener('click', () => { if (narrowLayout.matches) setDrawer(false); });
  const li = h('li', {}, link);
  li._refs = { link, name, counts };
  return li;
}

function updateProjectItem(li, project) {
  const { link, name, counts } = li._refs;
  let selected;
  let target;
  if (project.all) { selected = app.view === 'all'; target = { view: 'all' }; }
  else if (project.home) { selected = app.view !== 'all' && !app.scope; target = {}; }
  else { selected = app.view !== 'all' && app.scope === project.projectId; target = { project: project.projectId }; }
  setAttr(link, 'href', hashFor(target));
  setAttr(link, 'aria-current', selected && !app.taskId ? 'page' : null);
  setAttr(link, 'title', project.workingDir ? displayPath(project.workingDir) : null);
  setClass(link, `proj-link${project.all ? ' proj-all' : ''}`);
  setText(name, project.name);
  const total = Number.isFinite(project.total) ? integerFormat.format(project.total) : '';
  renderInto(counts, `${project.active}:${project.waiting}:${total}`, () => {
    if (total) return h('span', { class: 'total num', title: `${total} tasks` }, total);
    return project.active ? [
      h('span', { class: 'count', title: `${project.active} active` }, String(project.active), srOnly(' active')),
      project.waiting ? h('span', { class: 'count wait', title: `${project.waiting} waiting for you` },
        icon('question'), String(project.waiting), srOnly(' waiting for you')) : null,
    ] : [];
  });
  setHidden(counts, !project.active && !total);
}

// Where a task works: its project, or "Folder: <name>" for a task on a bare folder.
function placeLabel(run) {
  return runProjectName(run) || `Folder: ${baseName(run.workingDir)}`;
}

function contractFor(run) {
  if (detail && detail.runId === run.runId && detail.contract) return detail.contract;
  return app.contractById.get(run.runId) || null;
}

// ---------- sidebar: task list ----------

function renderTaskList() {
  setHidden($('list-loading'), app.runsLoaded);
  const active = sortActive(scopedRuns().filter(isLive));
  const showProject = !app.scope;
  syncList($('active-list'), active, (r) => r.runId, createTaskRow, (row, r) => updateTaskRow(row, r, showProject));
  setHidden($('active-empty'), !app.runsLoaded || active.length > 0);
  setAttr($('more-button'), 'href', hashFor({ view: 'all', project: app.scope }));
  const scopeProject = app.scope ? projectById(app.scope) : null;
  setText($('tasks-scope'), scopeProject ? ` · ${scopeProject.name}` : '');
  setAttr($('tasks-heading'), 'title', scopeProject ? `Active tasks · ${scopeProject.name}` : null);
}

function createTaskRow() {
  const st = h('span', { class: 'st' });
  const goal = h('span', { class: 'goal' });
  const meta = h('span', { class: 'meta' });
  const link = h('a', { class: 'task-row' }, st, h('span', {}, goal, meta));
  link.addEventListener('click', () => { if (narrowLayout.matches) setDrawer(false); });
  const li = h('li', {}, link);
  li._refs = { link, st, goal, meta };
  return li;
}

function updateTaskRow(li, run, showProject) {
  const r = li._refs;
  const sent = app.answers.get(run.runId);
  const answered = run.status === 'running' && !awaitingInput(run) && Boolean(sent) && Date.now() - sent.at < ANSWER_SENT_MS;
  const key = statusKey(run);
  setAttr(r.link, 'href', hashFor({ project: app.scope, task: run.runId }));
  setAttr(r.link, 'aria-current', run.runId === app.taskId ? 'page' : null);
  renderInto(r.st, key, () => statusIcon(key));
  setText(r.goal, run.goal || '(no goal)');
  setAttr(r.goal, 'title', run.goal || null);

  const parts = [];
  if (showProject || !runProjectName(run)) parts.push(placeLabel(run));
  if (key === 'waiting') parts.push(h('span', { class: 'wait-txt' }, 'Needs your answer'));
  else if (answered) parts.push(h('span', { class: 'sent-txt' }, 'Answer sent · resuming'));
  else if (key === 'queued') parts.push(`Queued ${dur(queuedMs(run))}`);
  else if (key === 'resuming') parts.push('Waiting to resume');
  else if (isActive(run)) {
    const stage = currentStage(run, app.progressById.get(run.runId));
    const time = dur(workingMs(run));
    parts.push(`${stage ? phaseLabel(own(STAGES, stage).phase) : own(STATUS, key).label} · ${app.offlineSince ? `${time} as of ${clock(app.lastOkAt)}` : time}`);
    if (overLimit(run, contractFor(run))) parts.push(h('span', { class: 'wait-txt' }, 'Over time limit'));
  } else {
    parts.push(`${own(STATUS, key).label} · ${when(run.completedAt || run.createdAt)}`);
  }
  const sig = parts.map((x) => (typeof x === 'string' ? x : `<${x.textContent}>`)).join('|');
  renderInto(r.meta, sig, () => parts.flatMap((x, i) => (i ? [' · ', x] : [x])));
}

// ---------- Now board ----------

function renderNow() {
  const project = app.scope ? projectById(app.scope) : null;
  const runs = scopedRuns();
  const live = runs.filter(isLive);
  const groups = {
    waiting: sortActive(live.filter(awaitingInput)),
    running: sortActive(live.filter((r) => r.status === 'running' && !awaitingInput(r))),
    resuming: sortActive(live.filter(awaitingResume)),
    queued: sortActive(live.filter((r) => r.status === 'pending')),
  };
  const finished = sortRecent(runs.filter((r) => !isLive(r))).slice(0, NOW_FINISHED_MAX);
  const showProject = !app.scope && app.projectsSupported === true;

  setText($('now-title'), project ? project.name : 'Now');
  const sub = $('now-sub');
  if (project) {
    renderInto(sub, `p:${project.workingDir}`, () => pathLine(project.workingDir));
  } else {
    let text = '';
    if (app.runsLoaded) {
      const parts = [];
      if (groups.running.length) parts.push(`${groups.running.length} running`);
      if (groups.waiting.length) parts.push(`${groups.waiting.length} waiting for you`);
      if (groups.resuming.length) parts.push(`${groups.resuming.length} waiting to resume`);
      if (groups.queued.length) parts.push(`${groups.queued.length} queued`);
      text = parts.length
        ? `${parts.join(' · ')}${groups.waiting.length ? '' : ' · nothing needs you'}`
        : 'Nothing running · nothing needs you';
    }
    renderInto(sub, `t:${text}`, () => text);
  }
  const meta = $('now-meta');
  setHidden(meta, !project);
  if (project) {
    renderInto(meta, JSON.stringify([project.channelId, project.defaultRunMode]), () => [
      h('span', {}, icon('send'), h('span', { class: 'lbl' }, 'Telegram chat'),
        project.channelId ? h('span', { class: 'mono' }, project.channelId) : h('span', { class: 'faint' }, 'none')),
      h('span', {}, h('span', { class: 'lbl' }, 'Default mode'), modeLabel(project.defaultRunMode))]);
  }
  setHidden($('edit-project-button'), !project);
  setHidden($('now-new-task'), !project && live.length === 0);
  setClass($('now-new-task'), `btn ${project ? 'btn-primary' : 'btn-secondary'}`);

  Object.entries(groups).forEach(([name, list]) => {
    setHidden($(`now-group-${name}`), list.length === 0);
    syncList($(`now-cards-${name}`), list, (r) => r.runId, createTaskCard, (card, r) => updateTaskCard(card, r, showProject));
  });
  const empty = app.runsLoaded && live.length === 0;
  setHidden($('now-empty'), !empty);
  if (empty) {
    renderInto($('now-empty'), project ? `p:${project.name}` : 'all', () => emptyState('dot',
      project ? `Nothing running in ${project.name}` : 'Nothing is running',
      'Start a task and the agent working on it shows up here.',
      project ? null : h('button', { class: 'btn btn-primary', type: 'button', onclick: () => openTaskDialog() }, icon('plus'), 'New task')));
  }

  setText($('finished-title'), project ? `Recently finished in ${project.name}` : 'Recently finished');
  syncList($('finished-list'), finished, (r) => r.runId, createAllRow, updateAllRow);
  setHidden($('finished-empty'), !app.runsLoaded || finished.length > 0);
  setAttr($('see-all'), 'href', hashFor({ view: 'all', project: app.scope }));
}

// "Waiting behind <goal> in <place>." — the running task started most recently.
function queueLine(run, max) {
  const running = app.runs.filter((r) => r.status === 'running' && r.runId !== run.runId)
    .sort((a, b) => driveStartMs(b) - driveStartMs(a));
  if (!running.length) return { sig: '', nodes: ['Starts when a runner is free.'] };
  const ahead = running[0];
  return {
    sig: `${ahead.runId}|${placeLabel(ahead)}`,
    nodes: ['Waiting behind ', h('b', {}, snippet(ahead.goal, max)), ` in ${placeLabel(ahead)}.`],
  };
}

function answerEcho(answer) {
  const at = answer.at ? ` at ${clock(answer.at)}` : '';
  const resuming = answer.at && Date.now() - answer.at < RESUMING_ECHO_MS ? ' Ant is resuming.' : '';
  return [icon('check'), h('span', {}, `${sentence(`You answered “${snippet(answer.text, 160)}”${at}`)}${resuming}`)];
}

function answerEchoSig(answer) {
  return `${answer.text}|${answer.at}|${answer.at && Date.now() - answer.at < RESUMING_ECHO_MS}`;
}

function stageDetail(run, stage, agents) {
  if (awaitingInput(run)) return 'asking you';
  if (!stage) return run.status === 'pending' ? 'waiting for a free runner' : 'starting';
  const info = own(STAGES, stage);
  if (info.phase === 'build') {
    const ant = agents && Array.isArray(agents.agents)
      ? agents.agents.find((a) => a.actorId === 'ide-ant' || a.actorId === 'baseline-ant') : null;
    return ant && ant.lastStepNumber > 0 ? `step ${ant.lastStepNumber} in progress` : 'in progress';
  }
  return info.detail || '';
}

function miniPipe(run, stage, agents) {
  const phases = isBaseline(run) ? BASELINE_PHASES : PHASES;
  const current = stage ? phases.findIndex((p) => p.key === own(STAGES, stage).phase) : -1;
  const waiting = awaitingInput(run);
  const label = current >= 0 ? phases[current].label : run.status === 'pending' ? 'Queued' : 'Plan';
  return h('div', { class: 'mini-pipe' },
    h('ol', { 'aria-hidden': 'true' }, phases.map((p, i) => h('li', {
      class: i < current ? 'done' : i === current ? `current${waiting ? ' wait' : ''}` : '',
    }))),
    h('span', {}, h('span', { class: 'stage' }, label), h('span', { class: 'muted' }, ` · ${stageDetail(run, stage, agents)}`),
      current >= 0 ? srOnly(`, stage ${current + 1} of ${phases.length}`) : null));
}

function whoLine(run, stage, agents, progress) {
  const info = stage ? own(STAGES, stage) : null;
  const actor = actorIdFor(info, run);
  if (run.status === 'pending') return h('div', { class: 'who' }, 'Queued - no agent working yet');
  if (!actor) {
    return h('div', { class: 'who' }, info ? `${capitalize(info.detail)} - no agent working` : 'Starting - no agent working yet');
  }
  const agent = agents && Array.isArray(agents.agents) ? agents.agents.find((a) => a.actorId === actor) : null;
  const quiet = quietMs(run, progress, agent, null);
  return h('div', { class: `who${quiet ? ' is-quiet' : ''}` },
    h('span', {}, h('span', { class: 'agent' }, actorName(actor)), workingText(run, 0, quiet)),
    modelChip(agentModel(agent), true));
}

function createTaskCard(run) {
  const goalId = `tc-${run.runId}`;
  const top = h('div', { class: 'tc-top' });
  const goalLink = h('a', { class: 'card-link' });
  const main = h('div', { class: 'tc-main' }, h('h3', { class: 'tc-goal', id: goalId }, goalLink));
  const pipe = h('div', {});
  const who = h('div', {});
  const queue = h('p', { class: 'queue-line', hidden: true });
  main.append(pipe, who, queue);
  const figs = h('div', { class: 'tc-figs' });
  const ask = askBox(run.runId, false);
  ask.section.classList.add('above');
  const echo = h('p', { class: 'answer-echo above', hidden: true });
  const card = h('article', { class: 'card task-card is-link', 'aria-labelledby': goalId }, top, main, figs, ask.section, echo);
  card._refs = { top, goalLink, pipe, who, queue, figs, ask, echo };
  return card;
}

function updateTaskCard(card, run) {
  const r = card._refs;
  const key = statusKey(run);
  setClass(card, `card task-card is-link${key === 'waiting' ? ' is-waiting' : ''}`);
  const projectName = runProjectName(run);
  const contract = app.contractById.get(run.runId);
  const over = overLimit(run, contract);
  const queued = run.status === 'pending';
  const resuming = awaitingResume(run);
  const timeText = queued ? `· queued ${dur(queuedMs(run))} ago` : `· started ${clock(run.createdAt)}`;
  renderInto(r.top, `${projectName}|${run.projectId}|${run.workingDir}|${timeText}|${key}|${over}|${run.source}`, () => [
    projectName && run.projectId
      ? h('a', { class: 'proj above', href: hashFor({ project: run.projectId }) }, projectName)
      : h('span', { class: 'proj', title: displayPath(run.workingDir) }, placeLabel(run)),
    h('span', {}, timeText),
    srcTag(run),
    h('span', { class: 'tc-badges' }, over ? overLimitBadge() : null, statusBadge(key))]);
  setAttr(r.goalLink, 'href', hashFor({ project: app.scope, task: run.runId }));
  setText(r.goalLink, run.goal || '(no goal)');
  setAttr(r.goalLink, 'title', run.goal || null);

  const waitingRoom = queued || resuming;
  setHidden(r.pipe, waitingRoom);
  setHidden(r.who, waitingRoom);
  setHidden(r.queue, !waitingRoom);
  if (waitingRoom) {
    const line = resuming
      ? { sig: 'resuming', nodes: ['A restart interrupted it. It picks up again when a runner is free.'] }
      : queueLine(run, 70);
    renderInto(r.queue, line.sig, () => line.nodes);
    renderInto(r.figs, queued ? `q|${dur(queuedMs(run))}` : 'r', () => (queued ? fig(dur(queuedMs(run)), '', 'in queue') : []));
  } else {
    const agents = app.agentsById.get(run.runId) || null;
    const progress = app.progressById.get(run.runId);
    const stage = currentStage(run, progress);
    const pipeSig = `${stage}|${key}|${stageDetail(run, stage, agents)}|${run.mode}`;
    renderInto(r.pipe, pipeSig, () => miniPipe(run, stage, agents));
    const actor = actorIdFor(stage ? own(STAGES, stage) : null, run);
    const agent = agents && Array.isArray(agents.agents) ? agents.agents.find((a) => a.actorId === actor) : null;
    const quiet = quietMs(run, progress, agent, null);
    renderInto(r.who, `${stage}|${key}|${JSON.stringify(agentModel(agent))}|${dur(quiet)}`, () => whoLine(run, stage, agents, progress));

    const totals = agents ? agents.totals : null;
    const budget = contract && contract.costBudget ? ` of ${money(contract.costBudget)}` : '';
    const spent = totals && totals.cost ? money(totals.cost) : money({ amount: 0, currency: 'USD' });
    const time = dur(workingMs(run));
    const limit = timeLimitMs(contract);
    const timeSmall = Number.isFinite(limit) ? ` of ${limitDur(limit)}` : '';
    const timeLabel = elapsedLabel(run, false, true);
    renderInto(r.figs, `${time}|${timeSmall}|${timeLabel}|${over}|${spent}|${budget}`, () => [
      fig(time, timeSmall, timeLabel, over ? 'wait' : ''), fig(spent, budget, 'cost')]);
  }

  updateAskBox(r.ask, run);
  const answer = app.answers.get(run.runId);
  const echo = Boolean(answer) && !awaitingInput(run) && isActive(run);
  setHidden(r.echo, !echo);
  if (echo) renderInto(r.echo, answerEchoSig(answer), () => answerEcho(answer));
}

// Question box: one per card / one banner on the task page. Created once and only its
// text updated, so a half-typed answer survives every poll.
function askBox(runId, banner) {
  const fieldId = `ans-${runId}${banner ? '-b' : ''}`;
  const who = h('span', {}, 'Ant asks');
  const ago = h('span', { class: 'faint' });
  const due = h('span', { class: 'due', hidden: true });
  const question = h('p', { class: 'ask-q' });
  const textarea = h('textarea', { class: 'input', id: fieldId, rows: '1', placeholder: 'Your answer', maxlength: '4000' });
  const button = h('button', { class: 'btn btn-primary', type: 'submit' }, icon('send'), 'Send answer');
  const error = h('p', { class: 'field-error ask-error', hidden: true });
  const form = h('form', { class: 'ask-form', novalidate: true },
    h('label', { class: 'sr-only', for: fieldId }, 'Your answer'), textarea, button);
  const hint = h('p', { class: 'hint ask-hint' }, 'Ctrl+Enter to send');
  const section = h('section', { class: `ask${banner ? ' banner' : ''}`, 'aria-label': 'Ant asks you', hidden: true },
    h('div', { class: 'ask-head' }, icon('question'), who, ago, due), question, form, hint, error);
  const box = { section, who, ago, due, question, textarea, button, error, hint, runId, banner };
  form.addEventListener('submit', (event) => { event.preventDefault(); sendAnswer(box); });
  textarea.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) { event.preventDefault(); sendAnswer(box); }
  });
  return box;
}

function updateAskBox(box, run) {
  const waiting = awaitingInput(run);
  setHidden(box.section, !waiting);
  if (!waiting) return;
  setText(box.who, 'Ant asks');
  setText(box.question, run.pendingQuestion);
  // AB#837: when the wait began and when it times out, from the task's progress.
  const doc = progressFor(run);
  const since = doc ? toMs(doc.awaitingAnswerSince) : NaN;
  setText(box.ago, Number.isFinite(since) ? `· ${dur(Math.max(1000, nowMs() - since))} ago` : '');
  const deadline = isPaused(run) ? run.pauseExpiresAt || null : doc && doc.answerDeadline ? doc.answerDeadline : null;
  setText(box.due, deadline ? `Answer by ${when(deadline)}` : '');
  setHidden(box.due, !deadline);
}

async function sendAnswer(box) {
  if (box.button.disabled) return; // a send is already in flight
  const runId = box.runId;
  const answer = box.textarea.value.trim();
  if (!answer) {
    showError(box.error, 'Type an answer first.');
    box.textarea.focus();
    return;
  }
  box.button.disabled = true;
  try {
    await api(runPath(runId, '/answer'), { method: 'POST', body: JSON.stringify({ answer }) });
    // The banner box is shared across task pages: only clear it if it still shows this task.
    if (box.runId === runId) {
      box.textarea.value = '';
      showError(box.error, '');
    }
    app.answers.set(runId, { text: answer, at: Date.now() });
    app.waitEndedAt.set(runId, Date.now());
    saveSession();
    announce('Answer sent to Ant');
    // Optimistically clear the question; the next poll is authoritative.
    const listed = app.runs.find((r) => r.runId === runId);
    if (listed) delete listed.pendingQuestion;
    if (detail && detail.runId === runId && detail.run) {
      detail.run = { ...detail.run, pendingQuestion: null };
      scheduleDetail(0);
    }
    const hadFocus = !box.banner && box.section.contains(document.activeElement);
    renderAll();
    if (!box.banner && (hadFocus || document.activeElement === document.body)) {
      // The card moved from "Waiting for you" to "Running": keep the owner's place on it.
      const link = document.querySelector(`#now-cards .tc-goal a[href*="${CSS.escape(runId)}"]`);
      if (link) link.focus();
      else $('main').focus({ preventScroll: true }); // the task already finished: keep focus in the page
    }
  } catch (err) {
    if (box.runId === runId) showError(box.error, `Couldn't send the answer: ${err.message}`);
  } finally {
    box.button.disabled = false;
  }
}



function outcomeChecks(run) {
  const criteria = run.outcome && Array.isArray(run.outcome.successCriteria) ? run.outcome.successCriteria : [];
  if (!criteria.length) return null;
  return { passed: criteria.filter((c) => String(c.status).toLowerCase() === 'pass').length, total: criteria.length };
}



// A finished task that never got a runner: stopped while still queued.
function stoppedBeforeStart(run, progressKnown) {
  const outcomeSteps = run.outcome ? Number(run.outcome.totalSteps) || 0 : 0;
  return run.status === 'stopped' && progressKnown && !app.driveStartById.has(run.runId) && outcomeSteps === 0;
}



// ---------- page frame ----------

// A #project link to a project that does not exist (or is archived) must not show an
// empty "Now" as if it were that project: drop it and say so, like a bad task link.
function validateScope() {
  if (!app.scope) return;
  let unknown = false;
  if (app.projectsSupported === false) unknown = true;
  else if (app.projectsSupported === true && app.projectsLoaded) unknown = !visibleProjects().some((p) => p.projectId === app.scope);
  if (!unknown) return;
  app.scope = null;
  history.replaceState(null, '', hashFor({ task: app.taskId, tab: app.tab }));
  showError($('route-error'), "That link points to a project that doesn't exist or was archived, so you are on Now instead.");
}

function renderAll() {
  validateScope();
  renderConnection();
  renderSystemModel();
  renderProjects();
  renderTaskList();
  const showDetail = Boolean(app.taskId);
  const showAll = !showDetail && app.view === 'all';
  setHidden($('now-view'), showDetail || showAll);
  setHidden($('all-view'), !showAll);
  setHidden($('detail'), !showDetail);
  if (showAll) renderAllTasks();
  else if (!showDetail) renderNow();
  if (detail && detail.run) renderDetail(detail);
  renderTitles();
}

// ---------- All tasks ----------

// Result filters in the badges' vocabulary (AB#839). The succeeded filter is left for tasks
// with no verdict (baselines, tasks the judges never decided), so it says so; it is hidden
// at 0 like every other chip.
const ALL_FILTERS = [['all', 'All'],
  ...['running', 'queued', 'accepted', 'nochange', 'review', 'rejected'].map((k) => [k, STATUS[k].label]),
  ['succeeded', `${STATUS.succeeded.label} · no verdict`],
  ...['failed', 'stopped'].map((k) => [k, STATUS[k].label])];

function filterKey(run) {
  const key = statusKey(run);
  if (key === 'waiting') return 'running';
  if (key === 'resuming') return 'queued';
  return key === 'interrupted' ? 'failed' : key;
}

function runMatches(run, query) {
  const q = query.toLowerCase();
  return [run.goal, run.workingDir, displayPath(run.workingDir), runProjectName(run), run.runId]
    .some((value) => String(value || '').toLowerCase().includes(q));
}

// The project and search narrowing (the result chips count within it).
function allRuns() {
  let runs = app.runs;
  if (app.allProject === '~none') runs = runs.filter((r) => !r.projectId);
  else if (app.allProject) runs = runs.filter((r) => r.projectId === app.allProject);
  const query = app.allQuery.trim();
  return query ? runs.filter((r) => runMatches(r, query)) : runs;
}

function allVisible() {
  const runs = allRuns().filter((r) => app.allFilter === 'all' || filterKey(r) === app.allFilter);
  return [...sortActive(runs.filter(isLive)), ...sortRecent(runs.filter((r) => !isLive(r)))];
}

// "Today", "Yesterday", "Earlier this week", "Last week", then "September 2026".
function dateGroup(run) {
  if (isLive(run)) return 'Active';
  const day = new Date(sortTime(run));
  day.setHours(0, 0, 0, 0);
  const today = new Date();
  today.setHours(0, 0, 0, 0);
  const days = Math.round((today - day) / DAY_MS);
  if (days <= 0) return 'Today';
  if (days === 1) return 'Yesterday';
  const sinceMonday = (today.getDay() + 6) % 7;
  if (days <= sinceMonday) return 'Earlier this week';
  if (days <= sinceMonday + 7) return 'Last week';
  return day.toLocaleDateString(undefined, { month: 'long', year: 'numeric' });
}

// The match stays visible in a one-line cell: past ~40 characters the text starts
// 20 characters before it.
function markMatch(text, query) {
  let value = String(text);
  if (!query) return value;
  let i = value.toLowerCase().indexOf(query.toLowerCase());
  if (i < 0) return value;
  if (i > 40) {
    value = `…${value.slice(i - 20)}`;
    i = 21;
  }
  return [value.slice(0, i), h('mark', {}, value.slice(i, i + query.length)), value.slice(i + query.length)];
}

function matchCountText(n) {
  return `${plural(n, 'task')} match${n === 1 ? 'es' : ''}`;
}

function renderAllTasks() {
  const base = allRuns();
  const counts = { all: base.length };
  base.forEach((r) => { const k = filterKey(r); counts[k] = (counts[k] || 0) + 1; });
  syncList($('status-filters'), ALL_FILTERS, (f) => f[0],
    (f) => h('button', { type: 'button', class: 'filter-chip', 'data-filter': f[0] }),
    (button, [value, label]) => {
      const n = counts[value] || 0;
      renderInto(button, `${label}|${n}`, () => [label, h('span', { class: 'n' }, integerFormat.format(n))]);
      setAttr(button, 'aria-pressed', app.allFilter === value ? 'true' : 'false');
      setHidden(button, value !== 'all' && n === 0 && app.allFilter !== value);
    });

  const select = $('project-filter');
  const archived = app.projects.filter((p) => p.archived);
  const sig = JSON.stringify([app.projectsSupported, app.projects.map((p) => [p.projectId, p.name, p.archived])]);
  if (select.dataset.sig !== sig) {
    select.dataset.sig = sig;
    select.replaceChildren(h('option', { value: '' }, 'All projects'),
      ...visibleProjects().map((p) => h('option', { value: p.projectId }, p.name)),
      archived.length ? h('optgroup', { label: 'Archived' }, archived.map((p) => h('option', { value: p.projectId }, p.name))) : null,
      h('option', { value: '~none' }, 'Not in a project'));
  }
  // An unknown project in the link is dropped silently once the projects are known.
  if (app.allProject && app.allProject !== '~none' && app.projectsLoaded && !projectById(app.allProject)) {
    app.allProject = '';
    if (app.view === 'all' && !app.taskId) history.replaceState(null, '', allHash());
  }
  if (select.value !== app.allProject) select.value = app.allProject;
  setHidden($('project-filter-wrap'), app.projectsSupported !== true);
  setHidden($('all-search-clear'), !app.allQuery);

  const rows = allVisible();
  const shown = rows.slice(0, app.allLimit);
  const totals = new Map();
  rows.forEach((r) => { const g = dateGroup(r); totals.set(g, (totals.get(g) || 0) + 1); });
  const groups = [];
  shown.forEach((r) => {
    const name = dateGroup(r);
    let group = groups.find((g) => g.name === name);
    if (!group) { group = { name, total: totals.get(name), rows: [] }; groups.push(group); }
    group.rows.push(r);
  });
  syncList($('all-list'), groups, (g) => g.name, createDateGroup, updateDateGroup);

  const query = app.allQuery.trim();
  const filterLabel = app.allFilter !== 'all' ? (ALL_FILTERS.find((f) => f[0] === app.allFilter) || [])[1] : '';
  const empty = app.runsLoaded && rows.length === 0;
  setHidden($('all-empty'), !empty);
  if (empty) {
    renderInto($('all-empty'), `${query}|${app.allFilter}|${app.allProject}`, () => emptyState(query ? 'search' : 'dash',
      query ? `No tasks match “${query}”` : 'No tasks here',
      query ? (filterLabel ? `The ${filterLabel} filter is on too.` : 'Try fewer words, a folder name or a task ID.') : 'Try another filter.',
      h('div', { class: 'acts' },
        query ? h('button', { class: 'btn btn-secondary', type: 'button', onclick: () => setAllQuery('') }, 'Clear search') : null,
        filterLabel ? h('button', { class: query ? 'btn btn-ghost' : 'btn btn-secondary', type: 'button', onclick: () => setAllFilter('all') }, 'Show all results') : null)));
  }
  const more = rows.length - shown.length;
  setHidden($('all-more-row'), more <= 0);
  setText($('all-more'), `Show ${Math.min(more, ALL_PAGE)} more`);
  setText($('all-showing'), `Showing ${integerFormat.format(shown.length)} of ${integerFormat.format(rows.length)}`);
  const filtered = Boolean(query) || app.allFilter !== 'all' || Boolean(app.allProject);
  let sub = 'Loading tasks…';
  if (app.runsLoaded) sub = filtered ? matchCountText(rows.length) : `${integerFormat.format(rows.length)} ${rows.length === 1 ? 'task' : 'tasks'}`;
  setText($('all-sub'), sub);
}

let dateGroupSeq = 0;

function createDateGroup(group) {
  dateGroupSeq += 1;
  const id = `date-group-${dateGroupSeq}`;
  const title = h('span', {});
  const count = h('span', { class: 'faint' });
  const list = h('ul', { class: 'rlist' });
  const section = h('section', { class: 'date-group', 'aria-labelledby': id }, h('h2', { id }, title, count), list);
  section._refs = { title, count, list };
  setText(title, group.name);
  return section;
}

function updateDateGroup(section, group) {
  const r = section._refs;
  setText(r.title, group.name);
  setText(r.count, integerFormat.format(group.total));
  syncList(r.list, group.rows, (run) => run.runId, createAllRow, updateAllRow);
}

let searchTimer = null;
let searchAnnounceTimer = null;

function onSearchInput() {
  app.allQuery = $('all-search').value;
  app.allLimit = ALL_PAGE;
  renderAllTasks();
  clearTimeout(searchTimer);
  searchTimer = setTimeout(() => {
    if (app.view === 'all' && !app.taskId) history.replaceState(null, '', allHash());
    refreshSideData().then(renderAllTasks);
  }, SEARCH_DEBOUNCE_MS);
  clearTimeout(searchAnnounceTimer);
  searchAnnounceTimer = setTimeout(() => {
    if (app.view === 'all' && !app.taskId) announce(matchCountText(allVisible().length));
  }, SEARCH_ANNOUNCE_MS);
}

function setAllQuery(value) {
  clearTimeout(searchTimer);
  $('all-search').value = value;
  app.allQuery = value;
  app.allLimit = ALL_PAGE;
  history.replaceState(null, '', allHash());
  renderAllTasks();
  $('all-search').focus();
  refreshSideData().then(renderAllTasks);
}

function setAllFilter(value) {
  app.allFilter = value;
  app.allLimit = ALL_PAGE;
  history.replaceState(null, '', allHash());
  renderAllTasks();
  refreshSideData().then(renderAllTasks);
}

function createAllRow() {
  const s = h('span', { class: 's' });
  const gt = h('span', { class: 'gt' });
  const src = h('span', { class: 'src' });
  const g = h('span', { class: 'g' }, gt, src);
  const p = h('span', { class: 'p' });
  const w = h('span', { class: 'w' });
  const o = h('span', { class: 'o' });
  const c = h('span', { class: 'c num' });
  const link = h('a', { class: 'rrow r2' }, s, g, p, w, o, c);
  const li = h('li', {}, link);
  li._refs = { link, s, gt, src, p, w, o, c };
  return li;
}

function updateAllRow(li, run) {
  const r = li._refs;
  const key = statusKey(run);
  const onAll = app.view === 'all';
  setAttr(r.link, 'href', hashFor({ project: onAll ? null : app.scope, task: run.runId }));
  const finishedAt = run.completedAt && !notResumable(run) && !isLive(run);
  setAttr(r.link, 'title', finishedAt ? `Finished ${fullDate(run.completedAt)}` : `Started ${fullDate(run.createdAt)}`);
  renderInto(r.s, key, () => statusBadge(key));
  const query = onAll ? app.allQuery.trim() : '';
  const goal = run.goal || '(no goal)';
  renderInto(r.gt, `${goal}|${query}`, () => markMatch(goal, query));
  setAttr(r.gt, 'title', run.goal || null);
  renderInto(r.src, String(run.source || ''), () => srcTag(run) || []);
  // Inside a project page the project cell stays empty, so the columns still line up.
  const place = !onAll && app.scope && runProjectName(run) ? '' : placeLabel(run);
  setClass(r.p, `p${runProjectName(run) ? '' : ' none'}`);
  renderInto(r.p, `${place}|${query}`, () => markMatch(place, query));
  setText(r.w, finishedAt ? when(run.completedAt) : when(run.createdAt));
  const outcome = outcomeText(run);
  setText(r.o, outcome);
  setAttr(r.o, 'title', outcome || null);
  const totals = agentsTotals(run.runId);
  setText(r.c, totals && totals.cost ? money(totals.cost) : '—');
  setAttr(r.c, 'title', 'Cost');
}

function renderTitles() {
  const run = detail && detail.run;
  const project = app.scope ? projectById(app.scope) : null;
  let title = app.view === 'all' ? 'All tasks' : project ? project.name : 'Now';
  if (app.taskId) title = run ? snippet(run.goal, 60) || 'Task' : 'Task';
  // Derived on every render from current state, so it clears as soon as no task is
  // parked on a question (including right after answering in this page).
  const waiting = (run && awaitingInput(run))
    || app.runs.some((r) => awaitingInput(r) && !(run && r.runId === run.runId));
  const full = `${waiting ? 'Input needed · ' : ''}${title} · ${BASE_TITLE}`;
  if (document.title !== full) document.title = full;
}

// ---------- detail state + polling ----------

let detail = null;
let detailTimer = null;
let generation = 0;

function newDetailState(runId) {
  return {
    runId,
    run: null,
    progress: null,
    ledger: [],
    agents: null,
    contract: null,
    proposed: null,
    acceptance: null,
    diff: null,
    contractTries: 0,
    acceptanceTries: 0,
    diffTries: 0,
    proof: null,
    proofError: '',
    proofTries: 0,
    terminalSeen: false,
    finalRefreshDone: false,
    done: false,
    busy: false,
    renderedLedgerKey: '',
    renderedDiff: undefined,
    lastStatusKey: '',
    ask: null,
    ship: null,
    shipLoading: false,
    shipBusy: false,
    shipConfirm: null,
    shipError: '',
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
  if (!terminal && !firstLook && !state.diff) {
    const stage = currentStage(state.run, state.progress);
    if (stage && DIFF_READY_STAGES.has(stage)) late.diff = true;
  }
  if (late.acceptance) wants.acceptance = getOnce(runPath(id, '/acceptance'));
  if (late.diff) wants.diff = getOnce(runPath(id, '/diff'));
  // AB#875: a feature run's per-test proof, written when it is graded; only feature runs ask.
  if (isFeatureRun(state.run) && (coreWanted || proofPending(state))) wants.proof = getOnce(runPath(id, '/proof'));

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
        // AB#905: a refused compile sealed nothing; its drafted checks are what it proposed.
        if (key === 'contract' && value.refused) { state.proposed = value; state.contractTries = LATE_ARTIFACT_ATTEMPTS; }
        else if (key === 'ledger') state.ledger = Array.isArray(value) ? value.filter((e) => !isControlPlaneEntry(e)) : [];
        else state[key] = value;
      }
      // 204 for progress/agents/ledger keeps the last known value: the engine's
      // atomic swap can make a document briefly unreadable; it never disappears.
    } else if (key === 'proof' && result.reason && result.reason.status === 409) {
      state.proofError = result.reason.message; // the records do not verify: say so, show no proof
      state.proofTries = LATE_ARTIFACT_ATTEMPTS;
    } else if (key === 'contract' && result.reason && result.reason.status === 404) {
      if (terminal) state.contractTries += 1; // not sealed yet: keep asking while live
    } else if (!failure) {
      failure = { key, error: result.reason };
    }
  });
  if (terminal && wants.proof && !state.proof) state.proofTries += 1;
  if (!firstLook && terminal) {
    if (late.acceptance && !state.acceptance) state.acceptanceTries += 1;
    if (late.diff && !state.diff) state.diffTries += 1;
  }

  // A network failure (no HTTP status) is the connection banner's job, not a panel line.
  if (failure && !failure.error.status) {
    // Nothing to show yet and no connection: say so instead of an empty page.
    const blank = failure.key === 'run' && !state.run;
    failure = null;
    if (blank) {
      showError($('detail-error'), "Can't load this task while the connection is down. It loads as soon as AQueen is back.");
      scheduleDetail();
      return;
    }
  }
  if (failure && failure.key === 'run') {
    const notFound = failure.error.status === 404;
    showError($('detail-error'), notFound ? 'This task does not exist on this host.' : `Couldn't load the task: ${failure.error.message}`);
    if (notFound) { setHidden($('detail-body'), true); state.done = true; return; }
  } else if (failure) {
    showError($('detail-error'), `Couldn't load ${failure.key === 'ledger' ? 'steps' : failure.key}: ${failure.error.message}`);
  } else {
    showError($('detail-error'), '');
  }

  if (state.run) {
    if (state.progress) {
      app.progressById.set(state.runId, state.progress);
      noteProgress(state.runId, state.progress);
    }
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
    if (!pending.acceptance && !pending.diff && !contractPending && !proofPending(state)) {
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
  resetList($('agents'));
  resetList($('checks'));
  resetList($('timeline'));
  resetList($('pipeline'));
  ['changes', 'verdict', 'detail-figs', 'crumbs', 'about', 'detail-status', 'detail-activity', 'detail-when', 'ship-body', 'ship-when',
    'run-problem', 'resumed-note', 'applied-note', 'pipe-none', 'changes-applied', 'answer-echo',
    'steps-empty', 'changes-empty'].forEach((id) => { $(id).replaceChildren(); delete $(id).dataset.sig; });
  showError($('answer-error'), '');
  showError($('detail-error'), '');
  $('answer').value = '';
  setCancelConfirm(false);
  resetGoalClamp();
  setHidden($('answer-echo'), true);
  setHidden($('detail-body'), true);
  detail = taskId ? newDetailState(taskId) : null;
  if (taskId) pollDetail(generation);
}

// ---------- task view ----------

function renderDetail(state) {
  if (!state.run || detail !== state) return;
  setHidden($('detail-body'), false);
  renderHeader(state);
  renderQuestion(state);
  renderPipeline(state);
  renderTabs(state);
  renderAgents(state);
  renderChecks(state);
  renderAbout(state);
  renderTimeline(state);
  renderChanges(state);
  renderVerdict(state);
  renderShip(state);
  announceStatus(state);
}

// Only meaningful moments are announced: a new question, and a stop.
function announceStatus(state) {
  const key = statusKey(state.run);
  const prev = state.lastStatusKey;
  if (prev && prev !== key) {
    if (key === 'waiting') announce('Ant asks you a question.');
    else if (key === 'stopped' && !state.stopAnnounced && ['running', 'waiting', 'queued', 'resuming'].includes(prev)) announce('Task stopped');
  }
  state.lastStatusKey = key;
}

// ADR-0022: the compiler's step-0 events share the ledger but are not steps
// (ControlPlaneLedger.IsControlPlane); every step view reads the ledger without them.
function isControlPlaneEntry(entry) {
  return Boolean(entry) && entry.stepNumber === 0
    && typeof entry.actorId === 'string' && entry.actorId.startsWith('control-plane/');
}

// Steps the page can show (the ledger) — the one source for the Steps tab, its count
// and the steps figure.
function stepCount(state) {
  return state.ledger.length;
}

// Steps the engine says ran; more than the ledger when details were not recorded.
function stepsRan(state) {
  const outcomeSteps = state.run.outcome ? Number(state.run.outcome.totalSteps) || 0 : 0;
  return Math.max(state.ledger.length, outcomeSteps);
}

function renderHeader(state) {
  const { run, contract } = state;
  const projectId = run.projectId || null;
  const projectName = runProjectName(run);
  const canSave = !projectId && app.projectsSupported === true;
  renderInto($('crumbs'), `${projectName}|${projectId}|${run.workingDir}|${canSave}|${run.source}`, () => [
    projectName
      ? (projectId ? h('a', { href: hashFor({ project: projectId }) }, projectName) : h('span', {}, projectName))
      : h('span', { class: 'crumb-label' }, 'Folder:'),
    h('span', { class: 'folder', title: displayPath(run.workingDir) }, icon('folder'), baseName(run.workingDir)),
    copyButton(displayPath(run.workingDir), 'Copy path', 'Copied path'),
    srcTag(run),
    canSave ? h('button', {
      type: 'button', class: 'copy-btn save-project',
      onclick: () => openProjectDialog({ name: baseName(run.workingDir), folder: run.workingDir }),
    }, icon('plus'), 'Save as project') : null]);
  setText($('detail-title'), run.goal || '(no goal)');
  updateGoalClamp();

  const key = statusKey(run);
  const active = isActive(run);
  const live = isLive(run);
  const offline = Boolean(app.offlineSince);
  const over = overLimit(run, contract);
  renderInto($('detail-status'), `${key}|${over}`, () => [statusBadge(key, true), over ? overLimitBadge() : null]);

  const stoppable = isStoppable(run);
  if (!stoppable && app.cancelRequested.delete(run.runId)) saveSession();
  const stopping = active && app.cancelRequested.has(run.runId);
  const confirmOpen = !$('cancel-confirm').hidden;
  setHidden($('cancel-button'), !stoppable || stopping);
  $('cancel-button').disabled = offline;
  setAttr($('cancel-button'), 'aria-describedby', offline ? 'stop-why' : null);
  setHidden($('stop-why'), !(offline && stoppable && !stopping));
  if (confirmOpen && (!stoppable || stopping || offline)) setCancelConfirm(false);

  const copy = live ? null : explain(state);
  // AB#905: a task that never started because of its goal leads with editing that goal.
  setHidden($('edit-goal-button'), !copy || !copy.editGoal);
  const again = $('run-again-button');
  setHidden(again, !copy || !copy.runAgain);
  if (copy && copy.runAgain) setClass(again, `btn ${copy.runAgain === 'primary' ? 'btn-primary' : 'btn-secondary'}`);
  // AB#857: every finished task can be followed up; it is the main action unless running
  // the same goal again (or editing it) is the fix. A task that never ran has nothing to follow.
  const follow = $('follow-up-button');
  setHidden(follow, !copy || copy.followUp === false);
  if (copy) setClass(follow, `btn ${copy.runAgain === 'primary' || copy.editGoal ? 'btn-secondary' : 'btn-primary'}`);
  const hint = copy ? [
    copy.editGoal ? 'Edit goal and start again: a new task from this goal, changed as you like.' : '',
    copy.runAgain ? 'Run again: the same goal, from scratch.' : '',
    copy.followUp === false ? '' : 'Follow up: a new instruction that builds on this result.',
  ].filter(Boolean).join(' ') : '';
  setText($('again-hint'), hint);
  setHidden($('again-hint'), !hint);

  const stage = currentStage(run, state.progress);
  const ran = stepsRan(state);
  const agent = liveAgent(state);
  const waitMs = modelWaitMs(run, state.progress, agent, state.ledger);
  if (copy) {
    renderInto($('detail-activity'), `f|${copy.why}`, () => copy.why);
  } else {
    const stopAt = app.cancelRequested.get(run.runId);
    const stopAge = stopping && stopAt ? Date.now() - stopAt : 0;
    const nowSig = [key, stage, stopping, stopAge > STOP_STALE_MS ? dur(stopAge) : '', ran,
      JSON.stringify(agentModel(agent)), dur(waitMs), dur(quietMs(run, state.progress, agent, state.ledger)),
      run.status === 'pending' ? queueLine(run, 60).sig : ''].join('|');
    renderInto($('detail-activity'), nowSig, () => activeWhy(state, stage, stopping, ran, waitMs));
  }
  const whenParts = whenLine(state);
  renderInto($('detail-when'), whenParts.map((p) => (typeof p === 'string' ? p : `<${p.textContent}>`)).join(''), () => whenParts);

  const box = copy && copy.box;
  setHidden($('run-problem'), !box);
  if (box) renderInto($('run-problem'), JSON.stringify(box), () => reasonBox(box));

  const resumed = resumeInfo(state);
  setHidden($('resumed-note'), !resumed);
  if (resumed) {
    renderInto($('resumed-note'), JSON.stringify(resumed), () => [icon('restart'), h('span', {},
      h('b', {}, `Resumed at ${clock(resumed.at)} after a restart.`), ` ${plural(resumed.before, 'step')} ran before it.`)]);
  }

  // Figures: checks, cost of budget, time of limit, steps of max.
  const checks = checkSummary(state);
  let checkFig;
  if (!contract && !checks.total) checkFig = ['—', null, live ? 'checks appear when the task is planned' : 'no checks recorded'];
  else if (!checks.total) checkFig = ['No checks', null, 'set for this task'];
  else if (checks.judged) checkFig = [`${checks.passed} / ${checks.total}`, null, 'checks passed', !active && checks.failed ? 'fail' : ''];
  else if (active) checkFig = [plural(checks.total, 'check'), null, 'verdict after the task finishes'];
  else checkFig = ['Not checked', null, plural(checks.total, 'check')];
  const totals = state.agents && state.agents.totals;
  const spent = totals && totals.cost ? totals.cost : { amount: 0, currency: contract && contract.costBudget ? contract.costBudget.currency : 'USD' };
  const limitMs = timeLimitMs(contract);
  const limitSmall = Number.isFinite(limitMs) ? ` of ${limitDur(limitMs)}` : '';
  const neverStarted = stoppedBeforeStart(run, true) && ran === 0;
  let timeFig;
  if (run.status === 'pending') timeFig = [dur(queuedMs(run)), '', 'in queue'];
  else if (awaitingResume(run)) {
    const ranFor = tookMs(run, state.ledger);
    timeFig = [ranFor === null ? '—' : dur(ranFor), '', 'waiting to resume · ran before the restart'];
  } else if (neverStarted) timeFig = [dur(toMs(run.completedAt) - toMs(run.createdAt)), '', 'in queue · never started'];
  else if (active) timeFig = [dur(workingMs(run)), limitSmall, elapsedLabel(run, over), over ? 'wait' : ''];
  else {
    // AB#837: the limit counts the agent's time only, so the owner's waits are shown apart.
    const took = tookMs(run, state.ledger);
    const waited = finishedWaitMs(state, took);
    if (took === null) timeFig = ['—', '', 'time not recorded'];
    else if (waited) timeFig = [dur(took - waited), limitSmall, `agent time · not counting ${dur(waited)} waiting for you`];
    else timeFig = [dur(took), limitSmall, 'agent time'];
  }
  const maxSteps = contract && contract.maxSteps && !isBaseline(run) ? ` of ${contract.maxSteps}` : '';
  const recorded = stepCount(state);
  // A Baseline task keeps its steps in memory: no step log means "not recorded", not 0.
  let stepFig;
  if (ran > recorded && recorded === 0) stepFig = [String(ran), maxSteps, 'steps ran (details not recorded)'];
  else if (ran > recorded) stepFig = [String(recorded), maxSteps, `steps recorded · the engine counted ${ran}`];
  else stepFig = isBaseline(run) && recorded === 0
    ? ['—', '', 'steps not recorded (Baseline)']
    : [String(recorded), maxSteps, 'steps'];
  const figs = [
    checkFig,
    [money(spent), contract && contract.costBudget ? ` of ${money(contract.costBudget)}` : '', 'cost'],
    timeFig,
    stepFig,
  ];
  renderInto($('detail-figs'), JSON.stringify(figs), () => figs.map((f) => fig(...f)));

  const files = state.diff && Array.isArray(state.diff.entries) ? state.diff.entries.length : 0;
  const applied = !live && files > 0;
  setHidden($('applied-note'), !applied);
  if (applied) {
    const where = run.shipState === 'kept' ? [' — committed on ', h('span', { class: 'mono' }, run.shipBranch), '.']
      : run.shipState === 'discarded' ? ' — discarded, the folder no longer has them.'
        : ' — applied to the folder, not committed.';
    renderInto($('applied-note'), `${files}|${run.workingDir}|${app.scope}|${run.shipState}|${run.shipBranch}`, () => [icon('files'), h('span', {},
      h('b', {}, `${plural(files, 'file')} changed`), ' in ', h('span', { class: 'mono' }, baseName(run.workingDir)),
      where),
    h('a', { href: hashFor({ project: app.scope, task: run.runId, tab: 'changes' }) }, 'See changes')]);
  }
}

function whenLine(state) {
  const { run } = state;
  if (run.status === 'pending') return [`Queued at ${clock(run.createdAt)} · `, h('b', {}, `${dur(queuedMs(run))} in queue`)];
  let text;
  if (isLive(run)) text = `Started ${when(run.createdAt)}`;
  else if (notResumable(run)) text = `Started ${when(run.createdAt)} · closed on ${shortDate(run.completedAt)} when AQueen restarted`;
  else if (stoppedByOwner(run) && stoppedBeforeStart(run, true) && stepsRan(state) === 0) text = `Queued at ${when(run.createdAt)}`;
  else {
    const took = tookMs(run, state.ledger);
    const waited = finishedWaitMs(state, took);
    text = `Finished ${when(run.completedAt)}${took !== null ? ` · took ${dur(took)}${waited ? ` in all, ${dur(waited)} of it waiting for you` : ''}` : ''}`;
  }
  return [text, app.offlineSince ? ` · last update ${clock(app.lastOkAt)}` : ''];
}

// Time a finished task spent waiting for the owner's answers (progress.ownerWaitMs);
// 0 when none was recorded or it does not fit inside the task's own time.
function finishedWaitMs(state, took) {
  const waited = state.progress ? Number(state.progress.ownerWaitMs) : NaN;
  return Number.isFinite(waited) && waited >= 1000 && took !== null && waited < took ? waited : 0;
}

// A resumed drive restarts progress.history, so ledger steps older than its first mark
// ran before the restart.
function resumeInfo(state) {
  const marks = phaseMarks(state.progress);
  if (!marks.length || !state.ledger.length) return null;
  const resumedAt = toMs(marks[0].startedAt);
  if (!Number.isFinite(resumedAt)) return null;
  const before = state.ledger.filter((e) => toMs(e.startedAt) < resumedAt).length;
  return before > 0 ? { at: marks[0].startedAt, before } : null;
}

// Long goals clamp to three lines with a "Show full goal" toggle.
function updateGoalClamp() {
  const title = $('detail-title');
  const toggle = $('goal-toggle');
  if (title.dataset.expanded === 'true') { setHidden(toggle, false); return; }
  title.classList.add('is-clamped');
  requestAnimationFrame(() => setHidden(toggle, !(title.scrollHeight > title.clientHeight + 2)));
}

function toggleGoal() {
  const title = $('detail-title');
  const expanded = title.dataset.expanded !== 'true';
  title.dataset.expanded = String(expanded);
  title.classList.toggle('is-clamped', !expanded);
  setText($('goal-toggle'), expanded ? 'Show less' : 'Show full goal');
  $('goal-toggle').setAttribute('aria-expanded', String(expanded));
}

function resetGoalClamp() {
  const title = $('detail-title');
  delete title.dataset.expanded;
  title.classList.add('is-clamped');
  setText($('goal-toggle'), 'Show full goal');
  $('goal-toggle').setAttribute('aria-expanded', 'false');
  setHidden($('goal-toggle'), true);
}



function liveAgent(state) {
  if (!isActive(state.run)) return null;
  const stage = currentStage(state.run, state.progress);
  const actor = actorIdFor(stage ? own(STAGES, stage) : null, state.run);
  if (!actor) return null;
  const agents = state.agents && Array.isArray(state.agents.agents) ? state.agents.agents : [];
  return agents.find((a) => a.actorId === actor) || { actorId: actor };
}

// The reason sentence of an active task: what it is doing, or what it waits for.
function activeWhy(state, stage, stopping, steps, waitMs) {
  const { run } = state;
  if (stopping) {
    const at = app.cancelRequested.get(run.runId);
    const age = at ? Date.now() - at : 0;
    if (age > STOP_STALE_MS) {
      return h('span', { class: 'c-wait' }, `Stop requested ${dur(age)} ago — the task hasn't responded.`);
    }
    return run.status === 'pending' ? 'Stop requested - it stops as soon as a runner picks it up.' : 'Stopping - stop requested.';
  }
  if (run.status === 'pending') return queueLine(run, 60).nodes;
  if (awaitingResume(run)) return `A restart interrupted it after ${plural(steps, 'step')}. It picks up again when a runner is free.`;
  if (awaitingInput(run)) return 'Ant needs an answer before it can go on.';
  const info = stage ? own(STAGES, stage) : null;
  const agent = liveAgent(state);
  const parts = [h('b', {}, info ? phaseLabel(info.phase) : 'Plan'), ' · '];
  if (agent) {
    const quiet = quietMs(run, state.progress, agent, state.ledger);
    parts.push(h('span', { class: waitMs || quiet ? 'c-wait' : '' }, h('b', {}, actorName(agent.actorId)), workingText(run, waitMs, quiet)), ' ');
    parts.push(modelChip(agentModel(agent), true));
  } else {
    parts.push(h('span', {}, info ? info.detail : 'starting'));
  }
  return parts;
}

function renderQuestion(state) {
  const { run } = state;
  if (!state.ask) {
    // The banner reuses the static #question-panel markup.
    state.ask = {
      section: $('question-panel'), who: $('question-title'), ago: $('question-ago'), due: $('question-due'),
      question: $('question-text'), textarea: $('answer'), button: $('answer-button'), error: $('answer-error'),
      hint: $('answer-hint'), runId: state.runId, banner: true,
    };
  }
  state.ask.runId = state.runId;
  updateAskBox(state.ask, run);
  const answer = app.answers.get(run.runId);
  const echo = Boolean(answer) && !awaitingInput(run) && isActive(run);
  setHidden($('answer-echo'), !echo);
  if (echo) renderInto($('answer-echo'), answerEchoSig(answer), () => answerEcho(answer));
}

// ---- pipeline (4 phases + end) ----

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
  const key = statusKey(run);
  const rejected = !active && key === 'rejected';
  const nothingToJudge = !active && key === 'nochange';

  const firstStart = new Map();
  marks.forEach((m) => {
    const phaseKey = own(STAGES, m.phase) ? own(STAGES, m.phase).phase : null;
    if (phaseKey && !firstStart.has(phaseKey)) firstStart.set(phaseKey, toMs(m.startedAt));
  });

  let reached = -1;
  phases.forEach((p, i) => { if (firstStart.has(p.key)) reached = i; });
  const liveStage = currentStage(run, state.progress);
  if (active && liveStage) {
    const idx = phases.findIndex((p) => p.key === own(STAGES, liveStage).phase);
    if (idx > reached) reached = idx;
  }
  if (reached === -1 && run.status === 'running') reached = 0;

  const endOfPhase = (i) => {
    for (let k = i + 1; k < phases.length; k += 1) {
      if (firstStart.has(phases[k].key)) return firstStart.get(phases[k].key);
    }
    const terminalMark = marks.find((m) => TERMINAL_PHASES.has(m.phase));
    if (terminalMark) return toMs(terminalMark.startedAt);
    if (!active && run.completedAt) return toMs(run.completedAt);
    return active ? nowMs() : NaN;
  };

  const items = phases.map((p, i) => {
    const start = firstStart.get(p.key);
    let ms = start !== undefined ? endOfPhase(i) - start : NaN;
    let status;
    if (run.status === 'pending') status = 'todo';
    else if (active) {
      if (i < reached) status = firstStart.has(p.key) ? 'done' : 'skipped';
      else if (i === reached) status = 'current';
      else status = 'todo';
      if (i === reached && start === undefined) ms = runElapsedMs(run);
    } else if (run.status === 'succeeded') {
      status = firstStart.has(p.key) || reached === -1 ? 'done' : 'skipped';
    } else if (reached === -1) {
      status = 'unreached';
    } else if (i < reached) {
      status = firstStart.has(p.key) ? 'done' : 'skipped';
    } else if (i === reached) {
      status = finishedMark ? 'done' : run.status === 'failed' ? 'failed' : 'stopped';
    } else {
      status = 'unreached';
    }
    return { ...p, status, ms };
  });
  // The judges' decision belongs to the Judge phase, whatever the mechanical result.
  const judge = items.find((p) => p.key === 'judge');
  if (judge && rejected) judge.status = 'failed';
  if (judge && nothingToJudge) { judge.status = 'skipped'; judge.nothingToJudge = true; }
  // A limit (time, steps, tokens, cost, a stall, no answer) ends the Ant loop: the stop is
  // in Build, whatever ran after it to wrap up. Later phases without a mark were not reached.
  const limit = own(LIMIT_STOPS, stopCondition(run).toLowerCase().replace(/[_-]/g, ''));
  if (!active && !awaitingResume(run) && limit) {
    const buildIndex = items.findIndex((p) => p.key === 'build');
    if (buildIndex >= 0) {
      items[buildIndex].status = 'stopped';
      items[buildIndex].limit = limit;
      items.slice(buildIndex + 1).forEach((p) => { if (!firstStart.has(p.key)) p.status = 'unreached'; });
    }
  }

  let end;
  if (active) end = { cls: 'faint', icon: null, label: 'Done' };
  else {
    const s = own(STATUS, key);
    end = { cls: `c-${s.cls}`, icon: s.icon, label: s.label };
  }
  return { items, end, liveStage, rejected };
}

const LIMIT_STOPS = {
  maxstepsexceeded: 'step limit',
  timeoutexceeded: 'time limit',
  tokenbudgetexceeded: 'token limit',
  costbudgetexceeded: 'cost limit',
  stuck: 'kept repeating',
  awaitinginputtimedout: 'no answer in time',
};

const PHASE_SPOKEN = {
  done: 'done', current: 'in progress', todo: 'not started', failed: 'not accepted',
  unreached: 'not reached', skipped: 'skipped', stopped: 'stopped here',
};

function renderPipeline(state) {
  const { run } = state;
  const key = statusKey(run);
  // A finished task without recorded phases (older tasks): one plain row, never four
  // "not reached" cells for data that was never written.
  const noHistory = !isLive(run) && phaseMarks(state.progress).length === 0;
  setHidden($('pipeline'), noHistory);
  setHidden($('pipe-none'), !noHistory);
  if (noHistory) {
    const s = own(STATUS, key);
    const neverStarted = stoppedByOwner(run) && stoppedBeforeStart(run, true) && stepsRan(state) === 0;
    renderInto($('pipe-none'), `${key}|${neverStarted}`, () => [
      h('span', {}, neverStarted ? 'It never started.' : 'Phase history was not recorded for this task (older tasks only).'),
      h('span', { class: `end-txt c-${s.cls}` }, icon(s.icon), s.label)]);
    return;
  }
  const { items, end, liveStage, rejected } = computePipeline(state);
  const waiting = awaitingInput(run);
  const paused = awaitingResume(run);
  const all = items.map((p) => {
    let sub;
    let short = null;
    let glyph = null;
    let tone = 'faint';
    if (p.status === 'done') { glyph = 'check'; tone = 'c-ok'; sub = Number.isFinite(p.ms) ? dur(p.ms) : 'done'; }
    else if (p.status === 'current') {
      glyph = 'dot'; tone = waiting ? 'c-wait' : 'c-run';
      const actor = actorIdFor(liveStage ? own(STAGES, liveStage) : null, run);
      const who = app.offlineSince ? 'last known' : actor ? `${actorName(actor)} now` : 'now';
      sub = `${waiting ? 'waiting for you' : who} · ${dur(p.ms)}`;
      short = `${waiting ? 'waiting' : app.offlineSince ? 'last known' : actor ? actorName(actor) : 'now'} · ${dur(p.ms)}`;
    } else if (p.status === 'failed') { glyph = 'x'; tone = 'c-fail'; sub = rejected && p.key === 'judge' ? 'not accepted' : 'failed here'; }
    else if (p.status === 'stopped' && paused) { glyph = 'restart'; tone = 'c-stop'; sub = 'paused by the restart'; }
    else if (p.status === 'stopped') { glyph = 'stop'; tone = 'c-stop'; sub = p.limit ? `stopped: ${p.limit}` : 'stopped here'; }
    else if (p.status === 'unreached') { glyph = 'dash'; sub = 'not reached'; }
    else if (p.status === 'skipped') { glyph = 'dash'; sub = p.nothingToJudge ? 'no edit to accept' : 'skipped'; }
    else sub = 'next';
    let spoken = PHASE_SPOKEN[p.status];
    if (p.status === 'failed' && !(rejected && p.key === 'judge')) spoken = 'failed here';
    if (p.nothingToJudge) spoken = 'no edit to accept';
    if (p.status === 'stopped' && paused) spoken = 'paused by the restart';
    if (p.status === 'stopped' && p.limit) spoken = `stopped here: ${p.limit}`;
    return { key: p.key, label: p.label, cls: `${p.status}${p.status === 'current' && waiting ? ' wait' : ''}`, glyph, tone, sub, short, spoken };
  });
  all.push({ key: 'end', end });
  setClass($('pipeline'), `pipe${isBaseline(run) ? ' pipe-3' : ''}`);
  syncList($('pipeline'), all, (p) => p.key, () => h('li', {}), (li, p) => {
    if (p.end) {
      setClass(li, 'end');
      renderInto(li, JSON.stringify(p.end), () => h('span', { class: `end-txt ${p.end.cls}` },
        p.end.icon ? icon(p.end.icon) : null, p.end.label));
      return;
    }
    setClass(li, p.cls);
    setAttr(li, 'aria-label', `${p.label}: ${p.spoken}`);
    setAttr(li, 'aria-current', p.cls.startsWith('current') ? 'step' : null);
    // A phone shows the short form of the live label, so the cell stays on one line.
    renderInto(li, `${p.cls}|${p.glyph}|${p.sub}|${p.short}`, () => [
      h('span', { class: 'bar' }),
      h('span', { class: 'ph' }, p.glyph ? h('span', { class: `st-icon ${p.tone}` },
        icon(p.glyph, p.glyph === 'dot' && !waiting ? 'pulse' : '')) : null, p.label),
      h('span', { class: 'sub' }, p.short
        ? [h('span', { class: 'sub-long' }, p.sub), h('span', { class: 'sub-short' }, p.short)] : p.sub)]);
  });
}

// ---- tabs ----

function renderTabs(state) {
  TABS.forEach((name) => {
    const button = $(`tab-${name}`);
    const selected = name === app.tab;
    setAttr(button, 'aria-selected', selected ? 'true' : 'false');
    setAttr(button, 'tabindex', selected ? '0' : '-1');
    setHidden($(`panel-${name}`), !selected);
  });
  // A Baseline task records no step log: no count rather than a misleading 0.
  const noStepLog = isBaseline(state.run) && stepCount(state) === 0;
  setText($('steps-count'), noStepLog ? '' : String(stepCount(state)));
  setHidden($('steps-count'), noStepLog);
  const files = state.diff && Array.isArray(state.diff.entries) ? state.diff.entries.length : null;
  // Count only from a diff document: "0" without one would claim no files changed.
  const filesKnown = files !== null;
  setText($('changes-count'), String(files || 0));
  setHidden($('changes-count'), !filesKnown);
}

function selectTab(name, { focus = false } = {}) {
  if (!detail || !detail.run || !TABS.includes(name)) return;
  app.tab = name;
  history.replaceState(null, '', hashFor({ project: app.scope, task: app.taskId, tab: name }));
  renderTabs(detail);
  if (name === 'changes') fillDiffs();
  if (focus) $(`tab-${name}`).focus();
}

function onTabKey(event) {
  const current = TABS.indexOf(app.tab);
  let next = null;
  if (event.key === 'ArrowRight') next = TABS[(current + 1) % TABS.length];
  else if (event.key === 'ArrowLeft') next = TABS[(current - 1 + TABS.length) % TABS.length];
  else if (event.key === 'Home') next = TABS[0];
  else if (event.key === 'End') next = TABS[TABS.length - 1];
  if (next) { event.preventDefault(); selectTab(next, { focus: true }); }
}

// ---- overview: agents ----

function renderAgents(state) {
  const { run } = state;
  const agents = state.agents && Array.isArray(state.agents.agents) ? [...state.agents.agents] : [];
  const live = liveAgent(state);
  if (live && !agents.some((a) => a.actorId === live.actorId)) agents.push({ actorId: live.actorId, placeholder: true });
  syncList($('agents'), agents, (a) => a.actorId, createAgentRow, (li, agent) => updateAgentRow(li, agent, run, live));

  const empty = agents.length === 0;
  const emptyNode = $('agents-empty');
  setHidden(emptyNode, !empty);
  setText(emptyNode.firstChild, empty
    ? (isActive(run) ? 'No agent has started yet.' : 'No model calls were recorded for this task.')
    : '');
  const totals = state.agents && state.agents.totals;
  setText($('agents-totals'), totals && totals.calls ? `${plural(totals.calls, 'call')} · ${money(totals.cost)}` : '');
}

// Built once per agent and updated in place, so an opened "+n more models" stays open.
function createAgentRow() {
  const avatar = h('span', { class: 'avatar', 'aria-hidden': 'true' });
  const name = h('b', {});
  const badge = h('span', {});
  const role = h('div', { class: 'role' });
  const model = h('div', { class: 'agent-model' });
  const moreSummary = h('summary', {});
  const moreList = h('ul', {});
  const more = h('details', { class: 'more-models', hidden: true }, moreSummary, moreList);
  const cost = h('div', { class: 'v num' });
  const li = h('li', { class: 'agent-row' }, avatar,
    h('div', {}, h('div', { class: 'nm' }, name, badge), role, model, more),
    h('div', { class: 'cost' }, cost, h('div', { class: 'l' }, 'cost')));
  li._refs = { avatar, name, badge, role, model, more, moreSummary, moreList, cost };
  return li;
}

function updateAgentRow(li, agent, run, live) {
  const r = li._refs;
  const known = own(ACTORS, agent.actorId) || { name: agent.actorId, role: '', av: '?' };
  const isLive = Boolean(live) && live.actorId === agent.actorId;
  setClass(li, `agent-row${isLive ? ' active' : ''}`);
  setText(r.avatar, known.av || '?');
  setText(r.name, known.name);
  const badgeKey = isLive ? (awaitingInput(run) ? 'waiting' : 'running') : '';
  renderInto(r.badge, badgeKey, () => (badgeKey ? statusBadge(badgeKey) : []));
  setText(r.role, [known.role,
    agent.calls ? plural(agent.calls, 'call') : isLive ? 'first call in progress' : '',
    agent.totalDurationMs ? dur(agent.totalDurationMs) : ''].filter(Boolean).join(' · '));
  setAttr(r.role, 'title', agent.placeholder ? null : `${formatTokens(agent.inputTokens)} in · ${formatTokens(agent.outputTokens)} out`
    + `${agent.cacheReadTokens || agent.cacheCreationTokens ? ` · cache ${formatTokens(agent.cacheReadTokens)} read, ${formatTokens(agent.cacheCreationTokens)} written` : ''}`);
  const model = agentModel(agent);
  renderInto(r.model, JSON.stringify(model), () => modelChip(model, false) || []);
  const others = Array.isArray(agent.models) && agent.models.length > 1 ? agent.models.slice(1) : [];
  setHidden(r.more, others.length === 0);
  setText(r.moreSummary, others.length ? `+${plural(others.length, 'more model')}` : '');
  renderInto(r.moreList, JSON.stringify(others), () => others.map((m) => h('li', {}, modelChip(m, false),
    ` · ${plural(Number(m.calls) || 0, 'call')}${m.cost ? ` · ${money(m.cost)}` : ''}`)));
  setText(r.cost, agent.cost ? money(agent.cost) : money({ amount: 0 }));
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

// AB#868: why each failed check failed, when the grader said (e.g. a neutralized Assert),
// from the same results criterionStatuses reads.
function criterionReasons(state) {
  const reasons = new Map();
  const outcome = state.run.outcome;
  let results = outcome && Array.isArray(outcome.successCriteria) && outcome.successCriteria.length > 0 ? outcome.successCriteria : null;
  for (let i = state.ledger.length - 1; !results && i >= 0; i -= 1) {
    const verification = state.ledger[i].verificationResult;
    const found = verification && Array.isArray(verification.criteriaResults) ? verification.criteriaResults : [];
    if (found.length > 0) results = found;
  }
  (results || []).forEach((c) => { if (c.reason) reasons.set(c.criterionId, String(c.reason)); });
  return reasons;
}

// ---- overview: Verify evidence (AB#875, "Add a feature" runs only) ----

function isFeatureRun(run) {
  return Boolean(run) && run.kind === 'add-feature';
}

function proofPending(state) {
  return isFeatureRun(state.run) && !state.proof && !state.proofError && state.proofTries < LATE_ARTIFACT_ATTEMPTS;
}

// The first unproven criterion's reason, null when every criterion is proven or no proof exists.
function unprovenReason(proof) {
  const criteria = proof && Array.isArray(proof.criteria) ? proof.criteria : [];
  const first = criteria.find((c) => !c.proven);
  return first ? String(first.reason || 'not proven') : null;
}

// The plain evidence line Verify shows for a feature run: the new tests, the old suite and the
// frozen build settings, or why the new tests do not prove the change.
function proofEvidence(state) {
  if (!isFeatureRun(state.run)) return '';
  if (state.proofError) return state.proofError;
  const proof = state.proof;
  if (!proof) return '';
  const criteria = Array.isArray(proof.criteria) ? proof.criteria : [];
  const tests = new Set((Array.isArray(proof.tests) ? proof.tests : []).map((t) => t.testId));
  const unproven = unprovenReason(proof);
  const added = unproven
    ? `Tests added: ${tests.size}, but they do not prove the change yet: ${unproven}`
    : `Tests added: ${tests.size} (each failed before your change and passes now, covering your change)`;
  const old = proof.oldSuite;
  const existing = old && old.held
    ? `existing tests: ${old.passed} ran and passed`
    : `existing tests: ${old && old.reason ? old.reason : 'not shown to still pass'}`;
  const frozen = proof.frozenFiles && proof.frozenFiles.unchanged
    ? 'build settings unchanged'
    : `build settings or existing tests changed${proof.frozenFiles && proof.frozenFiles.reason ? `: ${proof.frozenFiles.reason}` : ''}`;
  // AB#883: writes to frozen files the task refused and handed back to the agent.
  const refused = Number(proof.refusedEdits) > 0 ? `; ${plural(Number(proof.refusedEdits), 'refused edit')} to frozen files` : '';
  return criteria.length ? `${added}; ${existing}; ${frozen}${refused}${baselineRedEvidence(proof)}.` : '';
}

// AB#914: tests that already failed before the task, left out of it and still run.
const BASELINE_RED_ENDS = { 'still-red': 'still fails', 'now-green': 'now passes', missing: 'no longer runs', 'not-run': 'not checked' };

function baselineRedEvidence(proof) {
  const red = Array.isArray(proof.baselineRed) ? proof.baselineRed : [];
  if (!red.length) return '';
  const named = red.map((t) => `${t.testId} (${BASELINE_RED_ENDS[t.end] || t.end})`).join(', ');
  return `; already failing before the task and not part of it: ${named}`;
}

function renderVerifyEvidence(state) {
  const text = proofEvidence(state);
  setText($('verify-evidence'), text);
  setHidden($('verify-evidence'), !text);
}

// The contract names the checks; a task recorded without its contract still has the
// results (outcome.successCriteria, else the last verified step), so those stand in.
function checkSummary(state) {
  const statuses = criterionStatuses(state);
  const contracted = state.contract && Array.isArray(state.contract.criteria) ? state.contract.criteria : [];
  const criteria = contracted.length || state.contract
    ? contracted
    : [...statuses.keys()].map((id) => ({ id, description: id, checkKind: null, holdout: false }));
  let passed = 0;
  let failed = 0;
  let proseJudged = 0;
  criteria.forEach((c) => {
    const s = statuses.get(c.id);
    if (s === 'pass') passed += 1;
    else if (s === 'fail') failed += 1;
    else if (s === 'judged') proseJudged += 1;
  });
  // AB#876: a judged (prose-only) criterion of a feature run is not a machine check; the counts
  // are of the checks the tests and commands decided.
  return { total: criteria.length - proseJudged, passed, failed, judged: passed + failed > 0, statuses, criteria };
}

// AB#876: the judges' score of each judged criterion, by id, from the verdict (null before it).
function judgedScores(acceptance) {
  const l2 = acceptance && acceptance.gateL2;
  const list = l2 && Array.isArray(l2.criteria) ? l2.criteria : [];
  return new Map(list.map((c) => [c.criterionId, c]));
}

// "judged, not machine-proven: 0.85" (or "judged not met: 0.40, needs 0.70") for one judged criterion.
function judgedText(score, threshold) {
  if (!score || typeof score.score !== 'number') return 'Judged, not machine-proven';
  const value = Number(score.score).toFixed(2);
  return score.met ? `Judged, not machine-proven: ${value}` : `Judged not met: ${value}, needs ${Number(threshold).toFixed(2)}`;
}

// One check row's status and kind label. A judged criterion (prose-only, no machine
// check) without a result reads as the label alone, never "Not checked · Judged ...".
function checkRow(result, active, checkKind, judged) {
  const kind = own(CHECK_KINDS, checkKind) || String(checkKind || '');
  if (result === 'pass') return { glyph: 'check', text: 'Passed', cls: 'c-ok', kind };
  if (result === 'fail') return { glyph: 'x', text: 'Failed', cls: 'c-fail', kind };
  if (result === 'judged') {
    const met = judged && judged.score && typeof judged.score.score === 'number' ? judged.score.met : null;
    return { glyph: met === false ? 'x' : 'dash', text: judgedText(judged && judged.score, judged && judged.threshold),
      cls: met === false ? 'c-fail' : 'faint', kind: '' };
  }
  if (checkKind === 'judged') return { glyph: 'dash', text: kind, cls: 'faint', kind: '' };
  if (active) return { glyph: 'clock', text: 'Checked after Build', cls: 'faint', kind };
  return { glyph: 'dash', text: 'Not checked', cls: 'faint', kind };
}

function renderChecks(state) {
  const summary = checkSummary(state);
  const reasons = criterionReasons(state);
  const active = isActive(state.run);
  const scores = judgedScores(state.acceptance);
  const threshold = state.acceptance && state.acceptance.gateL2 ? state.acceptance.gateL2.threshold : null;
  setText($('checks-count'), summary.total && summary.judged ? `${summary.passed} of ${summary.total} passed` : '');
  // AB#876: machine-proven checks first, then the judged ones, so the two never read as one list.
  const ordered = [...summary.criteria].sort((a, b) =>
    Number(summary.statuses.get(a.id) === 'judged') - Number(summary.statuses.get(b.id) === 'judged'));
  syncList($('checks'), ordered, (c) => c.id, () => h('li', { class: 'check' }), (li, c) => {
    const result = summary.statuses.get(c.id);
    const { glyph, text, cls, kind } = checkRow(result, active, c.checkKind, { score: scores.get(c.id), threshold });
    const reason = result === 'fail' ? reasons.get(c.id) || '' : '';
    renderInto(li, JSON.stringify([glyph, text, c.description, kind, c.holdout, reason]), () => [
      h('span', { class: cls }, icon(glyph)),
      h('div', {}, h('div', { class: 'd' }, c.description || c.id),
        h('div', { class: 'k' }, h('span', { class: `r ${cls}` }, text), kind ? ` · ${kind}` : '',
          c.holdout ? h('span', { title: 'Withheld from the agent; only the Critic evaluates it.' }, ' · hidden from the agent') : null),
        reason ? h('div', { class: 'k check-reason' }, reason) : null)]);
  });
  let empty = '';
  if (summary.total === 0) {
    empty = state.contract ? 'No checks were set for this task.'
      : active ? 'Checks appear once planning is done.' : 'No checks were recorded for this task.';
  }
  setText($('checks-empty'), empty);
  setHidden($('checks-empty'), !empty);
  renderVerifyEvidence(state);
}

function renderAbout(state) {
  const { run, contract } = state;
  const projectName = runProjectName(run);
  // A Telegram task reports to the chat it came from: one row says both.
  const sameChat = run.source === 'telegram' && Boolean(run.channelId);
  const sources = {
    dashboard: 'Dashboard', api: 'API',
    telegram: sameChat ? `Telegram chat ${run.channelId} (updates go there too)` : 'Telegram',
  };
  const neverStarted = stoppedByOwner(run) && stoppedBeforeStart(run, true) && stepsRan(state) === 0;
  const rows = [
    projectName ? ['Project', projectName] : null,
    ['Folder', 'folder'],
    own(sources, run.source) ? ['Started from', 'source'] : null,
    run.channelId && !sameChat ? ['Updates go to', `Telegram chat ${run.channelId}`] : null,
    [neverStarted || run.status === 'pending' ? 'Queued at' : 'Started', fullDate(run.createdAt)],
    neverStarted && run.completedAt ? ['Removed', fullDate(run.completedAt)] : null,
    run.completedAt && !neverStarted && !notResumable(run) && !awaitingResume(run) ? ['Finished', fullDate(run.completedAt)] : null,
    run.completedAt && notResumable(run) ? ['Closed', `${fullDate(run.completedAt)} (after a restart)`] : null,
    ['Mode', modeLabel(run.mode)],
    own(TASK_KINDS, run.kind) ? ['Kind of task', own(TASK_KINDS, run.kind)] : null,
    run.followsRunId ? ['Follows up on', { follows: run.followsRunId, label: followsLabel(run.followsRunId) }] : null,
    contract && contract.tokenBudget ? ['Token limit', integerFormat.format(contract.tokenBudget)] : null,
    ['Task ID', 'id'],
  ].filter(Boolean);
  renderInto($('about'), JSON.stringify([rows, run.workingDir, run.runId, run.source]), () => rows.flatMap(([term, value]) => {
    let dd;
    if (value === 'folder') dd = h('dd', {}, pathLine(run.workingDir));
    else if (value === 'id') dd = h('dd', {}, copyButton(run.runId, 'Copy task ID', 'Copied task ID'));
    else if (value === 'source') dd = h('dd', {}, h('span', {}, run.source === 'telegram' ? [icon('send'), ' '] : null, own(sources, run.source)));
    else if (value && value.follows) dd = h('dd', {}, h('a', { href: hashFor({ project: app.scope, task: value.follows }) }, value.label));
    else dd = h('dd', {}, value);
    return [h('dt', {}, term), dd];
  }));
}

// AB#857: whether a finished task left file changes in its folder, for a succeeded task
// only: its captured diff when the task page has it, else the stored evidence flag. The
// diff is rebuilt from the step log and does not show a rollback, so for a failed or
// stopped task (whose edits may have been undone) this is null and nothing is said.
// Null too when unknown (no diff and no verdict).
function leftChanges(run) {
  if (!run || run.status !== 'succeeded') return null;
  if (detail && detail.runId === run.runId && detail.diff && Array.isArray(detail.diff.entries)) return detail.diff.entries.length > 0;
  if (run.evidencePresent === true || run.evidencePresent === false) return run.evidencePresent;
  return null;
}

// AB#857: the task a follow-up builds on, by its goal when the list has it.
function followsLabel(runId) {
  const parent = app.runs.find((r) => r.runId === runId);
  return parent && parent.goal ? `${snippet(parent.goal, 60)} (task ${shortTaskId(runId)})` : `Task ${shortTaskId(runId)}`;
}

// The short id Telegram shows too ("Started run 01M5ZTQX").
function shortTaskId(runId) {
  return String(runId || '').slice(0, 8);
}

// ---- steps ----

function stringify(value) {
  if (value === undefined || value === null) return '';
  const text = typeof value === 'string' ? value : JSON.stringify(value, null, 2);
  return text.length > OUTPUT_MAX_CHARS ? `${text.slice(0, OUTPUT_MAX_CHARS)}\n… (${text.length - OUTPUT_MAX_CHARS} more characters)` : text;
}

function stepTarget(action) {
  const input = action && action.input && typeof action.input === 'object' ? action.input : {};
  if (typeof input.path === 'string' && input.path) return input.path;
  if (typeof input.directory === 'string' && input.directory) return input.directory;
  if (action && action.kind === 'list_files') return 'project root';
  if (typeof input.question === 'string') return snippet(input.question, 80);
  if (typeof input.command === 'string') return snippet(input.command, 60);
  return '';
}

function testSummary(observed) {
  if (!observed || observed.lastTestExitCode === undefined || observed.lastTestExitCode === null) return '';
  const match = /Failed:\s+(\d+), Passed:\s+(\d+)/.exec(observed.lastTestOutput || '');
  if (match) return `Tests failing - ${match[1]} of ${Number(match[1]) + Number(match[2])} fail (exit ${observed.lastTestExitCode})`;
  return `Last test run exited ${observed.lastTestExitCode}`;
}

function stepTags(entry) {
  const tags = [];
  const output = entry.actualResult && entry.actualResult.output && typeof entry.actualResult.output === 'object'
    ? entry.actualResult.output : {};
  if (Array.isArray(output.entries)) tags.push(plural(output.entries.length, 'entry', 'entries'));
  if (typeof output.bytesRead === 'number') tags.push(`${output.bytesRead} bytes read`);
  if (typeof output.occurrencesReplaced === 'number') tags.push(plural(output.occurrencesReplaced, 'replacement'));
  const results = entry.verificationResult && Array.isArray(entry.verificationResult.criteriaResults)
    ? entry.verificationResult.criteriaResults : [];
  if (results.length) {
    const pass = results.filter((c) => String(c.status).toLowerCase() === 'pass').length;
    tags.push(h('span', { class: pass === results.length ? 'gate' : 'c-fail' }, `Checks ${pass}/${results.length} pass after this`));
  }
  if (entry.gate1Verdict && entry.gate1Verdict.verdict) {
    const verdict = String(entry.gate1Verdict.verdict).toLowerCase();
    tags.push(h('span', { class: verdict === 'proceed' || verdict === 'pass' ? 'gate' : 'c-wait' }, `Gate 1: ${verdict}`));
  }
  return tags;
}

function renderTimeline(state) {
  const { run } = state;
  const entries = state.ledger;
  const active = isActive(run);
  let emptyTitle = '';
  let emptyText = '';
  if (entries.length === 0 && (!active || isBaseline(run))) {
    emptyTitle = 'No steps';
    const ran = stepsRan(state);
    if (ran > 0) { emptyTitle = 'No step details'; emptyText = `${plural(ran, 'step')} ran (details not recorded).`; }
    else if (isBaseline(run)) emptyText = "Steps aren't recorded for Baseline tasks.";
    else if (stoppedBeforeStart(run, true)) emptyText = 'It never started.';
    else if (run.status === 'stopped') emptyText = 'The task stopped before the first step.';
    else emptyText = 'Steps were not recorded for this task.';
  }
  const emptyNode = $('steps-empty');
  setHidden(emptyNode, !emptyTitle);
  setHidden($('steps-panel'), Boolean(emptyTitle));
  if (emptyTitle) renderInto(emptyNode, emptyText, () => emptyState('dash', emptyTitle, emptyText));

  const resumed = resumeInfo(state);
  const quiet = `${dur(modelWaitMs(run, state.progress, liveAgent(state), entries))}/${dur(quietMs(run, state.progress, liveAgent(state), entries))}`;
  const key = `${entries.length}:${entries.length ? entries[entries.length - 1].finishedAt : ''}:${statusKey(run)}:${quiet}:${resumed ? resumed.at : ''}`;
  if (key === state.renderedLedgerKey) return;
  state.renderedLedgerKey = key;
  const items = entries.map((e) => ({ kind: 'step', entry: e }));
  // AB#836: a divider where AQueen restarted and the task picked up again.
  if (resumed) items.splice(resumed.before, 0, { kind: 'resume', at: resumed.at });
  if (active && run.status === 'running' && !isBaseline(run)) items.push({ kind: 'live' });
  const lastStep = entries.length ? entries[entries.length - 1].stepNumber : null;
  // Keyed by step number: an expanded step stays expanded across polls.
  syncList($('timeline'), items, (it) => (it.kind === 'step' ? it.entry.stepNumber : it.kind),
    (it) => (it.kind === 'step' ? createStepRow(it.entry, !active && it.entry.stepNumber === lastStep) : h('li', { class: 'step' })),
    (li, it) => {
      if (it.kind === 'live') updateLiveStep(li, state);
      else if (it.kind === 'resume') {
        renderInto(li, it.at, () => h('div', { class: 'step-live' }, h('span', {}), h('span', { class: 'c-stop' }, icon('restart')),
          h('span', { class: 'muted' }, `AQueen restarted. ${sentence(`The task resumed at ${clock(it.at)}`)}`), h('span', {})));
      } else updateStepRow(li, it.entry);
    });
}

function updateLiveStep(li, state) {
  const { run } = state;
  const waiting = awaitingInput(run);
  const n = stepCount(state) + 1;
  const agent = liveAgent(state);
  const waitMs = modelWaitMs(run, state.progress, agent, state.ledger);
  const quiet = quietMs(run, state.progress, agent, state.ledger);
  const name = agent ? actorName(agent.actorId) : 'The agent';
  let text = `${name} is working on this step`;
  if (waiting) text = 'Waiting for your answer';
  else if (waitMs) text = `${name} is waiting for the model for ${dur(waitMs)}`;
  else if (quiet) text = `${name} is working on this step · no new activity for ${dur(quiet)}`;
  renderInto(li, `${n}|${text}`, () => h('div', { class: 'step-live' },
    h('span', { class: 'n' }, `#${n}`),
    h('span', { class: waiting || waitMs || quiet ? 'c-wait' : 'c-run' }, icon(waiting ? 'question' : 'dot', waiting ? '' : 'pulse')),
    h('span', {}, h('span', { class: 'act' }, text),
      waiting ? null : h('span', { class: 'tags' }, h('span', { class: 'skel skel-line' })))));
}

function createStepRow(entry, open) {
  const details = h('details', {});
  if (open) details.open = true;
  const summary = h('summary', {});
  const body = h('div', { class: 'step-body' });
  details.append(summary, body);
  const li = h('li', { class: 'step' }, details);
  li.value = entry.stepNumber;
  li._refs = { summary, body };
  return li;
}

function updateStepRow(li, entry) {
  const sig = `${entry.finishedAt}:${entry.actualResult && entry.actualResult.status}`;
  if (li.dataset.sig === sig) return;
  li.dataset.sig = sig;
  const action = entry.chosenAction || {};
  const result = entry.actualResult || {};
  const verification = entry.verificationResult || null;
  const ok = String(result.status || 'ok').toLowerCase() !== 'error';
  const wall = toMs(entry.finishedAt) - toMs(entry.startedAt);
  const cost = entry.usage && entry.usage.cost ? money(entry.usage.cost) : '';
  const target = stepTarget(action);
  const tags = stepTags(entry);

  li._refs.summary.replaceChildren(
    h('span', { class: 'n' }, `#${entry.stepNumber}`),
    h('span', { class: ok ? 'c-ok' : 'c-fail' }, icon(ok ? 'check' : 'x'), srOnly(ok ? 'ok' : 'failed')),
    h('span', {}, h('span', { class: 'act' }, own(ACTIONS, action.kind) || action.kind || 'Step'),
      target ? h('span', { class: 'tgt' }, target) : null,
      tags.length ? h('span', { class: 'tags' }, tags.flatMap((t, i) => (i ? [' · ', t] : [t]))) : null),
    h('span', { class: 'right' }, h('span', { class: 'num' }, dur(wall)), cost ? h('span', { class: 'num' }, cost) : null, icon('chev', 'chev')));

  const input = action.input && typeof action.input === 'object' ? action.input : {};
  const output = result.output && typeof result.output === 'object' ? result.output : null;
  const observed = entry.observedState && entry.observedState.payload ? entry.observedState.payload : null;
  const kv = [];
  const add = (term, value) => { if (value) kv.push(h('dt', {}, term), h('dd', {}, value)); };
  add('Before', testSummary(observed));
  if (typeof input.oldString === 'string' || typeof input.newString === 'string') {
    add('Replaced', h('code', {}, String(input.oldString || '')));
    add('With', h('code', {}, String(input.newString || '')));
  }
  if (output && Array.isArray(output.entries)) {
    add('Found', output.entries.map((e) => `${e.name || e.path || ''}${e.kind === 'dir' ? '/' : ''}`).join(', '));
  }
  if (action.kind === 'ask_owner') {
    add('Question', typeof input.question === 'string' ? input.question : '');
    add('Answer', output && typeof output.answer === 'string' ? output.answer : '');
  }
  if (verification) add('Verified', verification.details);
  if (result.error) add('Error', h('span', { class: 'c-fail' }, stringify(result.error)));
  add('Agent', [actorName(entry.actorId), dur(wall), cost].filter(Boolean).join(' · '));

  const blocks = [h('dl', { class: 'kv' }, kv)];
  if (entry.gate1Verdict && entry.gate1Verdict.reason) {
    blocks.push(h('p', { class: 'gate-note' }, h('b', {}, `Gate 1 - ${entry.gate1Verdict.verdict}. `), entry.gate1Verdict.reason));
  }
  if (output && typeof output.content === 'string') {
    blocks.push(h('details', { class: 'raw' }, h('summary', { class: 'muted' }, 'File content'), h('pre', { class: 'pre' }, stringify(output.content))));
  }
  if (observed && typeof observed.lastTestOutput === 'string' && observed.lastTestOutput.length > 200) {
    blocks.push(h('details', { class: 'raw' }, h('summary', { class: 'muted' }, 'Test output'), h('pre', { class: 'pre' }, stringify(observed.lastTestOutput))));
  }
  const handled = output && (Array.isArray(output.entries) || typeof output.content === 'string'
    || typeof output.occurrencesReplaced === 'number' || action.kind === 'ask_owner');
  if (result.output !== undefined && result.output !== null && !handled) {
    blocks.push(h('details', { class: 'raw' }, h('summary', { class: 'muted' }, 'Output'), h('pre', { class: 'pre' }, stringify(result.output))));
  }
  li._refs.body.replaceChildren(...blocks);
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
  const { run, diff } = state;
  const entries = diff && Array.isArray(diff.entries) ? diff.entries : [];
  let empty = null;
  if (!diff) {
    if (isActive(run)) {
      const stage = currentStage(run, state.progress);
      const pastBuild = stage && ['verify', 'judge'].includes(own(STAGES, stage).phase);
      empty = ['clock', 'No changes yet', `Changes show up once ${pastBuild ? 'Verify has compared the files' : 'Build finishes'}.`];
    } else if (lateArtifactsPending(state).diff) {
      empty = ['clock', 'Checking for changes…', 'This takes a few seconds after a task finishes.'];
    } else if (isBaseline(run)) {
      empty = ['dash', 'No changes captured', noStepsFilesText(run)];
    } else if (run.status === 'stopped' && stepCount(state) === 0) {
      empty = ['dash', 'No changes', 'The task stopped before any file was edited.'];
    } else {
      empty = ['dash', 'No changes', 'No file changes were captured for this task.'];
    }
  } else if (entries.length === 0) {
    empty = ['dash', 'No changes', run.status === 'stopped' && !isBaseline(run) && stepCount(state) === 0
      ? 'The task stopped before any file was edited.'
      : statusKey(run) === 'nochange' ? 'The Ant finished without editing any file.' : 'This task did not change any files.'];
  }
  const emptyNode = $('changes-empty');
  setHidden(emptyNode, !empty);
  if (empty) renderInto(emptyNode, empty.join('|'), () => emptyState(...empty));
  setHidden($('changes-truncated'), !(diff && diff.truncated));
  const applied = !isLive(run) && entries.length > 0 && !run.shipState;
  setHidden($('changes-applied'), !applied);
  if (applied) {
    renderInto($('changes-applied'), run.workingDir, () => [icon('info'), h('span', {}, 'These edits are already in ',
      h('span', { class: 'mono', title: displayPath(run.workingDir) }, midPath(run.workingDir)),
      ', not committed. Review them there with ', h('code', {}, 'git diff'), '.'),
    copyButton(displayPath(run.workingDir), 'Copy path', 'Copied path')]);
  }

  // File headers render on arrival; each line diff is computed once, and only when
  // the Changes tab is open — never on every poll.
  if (state.renderedDiff !== diff) {
    state.renderedDiff = diff;
    setHidden($('changes-capped'), true);
    $('changes').replaceChildren(...entries.map(diffShell));
  }
  if (app.tab === 'changes') fillDiffs();
}

function diffShell(entry) {
  const status = String(entry.status || 'modified');
  const head = h('div', { class: 'files' },
    h('span', { class: `chip${status === 'added' ? ' s-ok' : status === 'deleted' ? ' s-fail' : ''}` }, capitalize(status)),
    h('span', { class: 'path' }, entry.path));
  const section = h('section', { class: 'panel diff-panel' }, head);
  section._entry = entry;
  section._head = head;
  return section;
}

let fillingDiffs = false;

async function fillDiffs() {
  if (fillingDiffs) return;
  fillingDiffs = true;
  let budget = DIFF_CELL_BUDGET;
  let capped = false;
  try {
    for (const section of [...$('changes').children]) {
      if (section._filled || !section._entry) continue;
      section._filled = true;
      const cells = (splitLines(section._entry.beforeContent).length + 1) * (splitLines(section._entry.afterContent).length + 1);
      const allowed = cells <= budget;
      if (allowed) budget -= cells;
      else capped = true;
      fillDiff(section, allowed);
      // Let the page paint and stay responsive between files.
      await new Promise((resolve) => { requestAnimationFrame(() => resolve()); });
    }
  } finally {
    fillingDiffs = false;
  }
  if (capped) setHidden($('changes-capped'), false);
}

function fillDiff(section, allowLineDiff) {
  const entry = section._entry;
  const head = section._head;
  const ops = allowLineDiff ? lineDiff(entry.beforeContent, entry.afterContent) : null;
  if (!ops) {
    section.append(h('div', { class: 'diff-side' },
      h('div', {}, h('p', { class: 'faint' }, 'Before'), h('pre', { class: 'pre' }, stringify(entry.beforeContent || '(empty)'))),
      h('div', {}, h('p', { class: 'faint' }, 'After'), h('pre', { class: 'pre' }, stringify(entry.afterContent || '(empty)')))));
    return;
  }
  const added = ops.filter((o) => o.type === 'add').length;
  const removed = ops.filter((o) => o.type === 'del').length;
  head.append(h('span', { class: 'delta' }, h('span', { class: 'a' }, `+${added}`), ' ', h('span', { class: 'd' }, `-${removed}`),
    srOnly(` (${plural(added, 'line')} added, ${removed} removed)`)));

  const keep = ops.map((op, i) => op.type !== 'ctx'
    || ops.slice(Math.max(0, i - DIFF_CONTEXT), i + DIFF_CONTEXT + 1).some((x) => x.type !== 'ctx'));
  const tbody = h('tbody', {});
  const row = (op) => h('tr', { class: op.type === 'ctx' ? '' : op.type },
    h('td', { class: 'ln' }, op.oldNo ? String(op.oldNo) : ''), h('td', { class: 'ln' }, op.newNo ? String(op.newNo) : ''),
    h('td', { class: 'mk' }, op.type === 'add' ? '+' : op.type === 'del' ? '-' : ''),
    h('td', {}, op.text, op.type !== 'ctx' ? srOnly(op.type === 'add' ? ' (added)' : ' (removed)') : null));
  let hidden = [];
  const flush = () => {
    if (!hidden.length) return;
    const rows = hidden;
    hidden = [];
    const button = h('button', { type: 'button' }, `Show ${plural(rows.length, 'unchanged line')}`);
    const fold = h('tr', { class: 'fold' }, h('td', { colspan: '4' }, button));
    button.addEventListener('click', () => fold.replaceWith(...rows.map(row)));
    tbody.append(fold);
  };
  if (!ops.some((op) => op.type !== 'ctx')) {
    tbody.append(h('tr', { class: 'fold' }, h('td', { colspan: '4' }, 'No line changes (identical content or line endings only).')));
  } else {
    ops.forEach((op, i) => {
      if (!keep[i]) { hidden.push(op); return; }
      flush();
      tbody.append(row(op));
    });
    flush();
  }
  section.append(h('table', { class: 'diff' }, h('caption', { class: 'sr-only' }, `Changes to ${entry.path}`), tbody));
}

// ---- ship (ADR-0025: Keep / Discard a finished task) ----

// The ship view comes from GET /ship once the task has finished; Keep and Discard answer
// with the same shape, so a click replaces it in place.
function loadShip(state) {
  if (state.ship || state.shipLoading || !state.run || isLive(state.run)) return;
  state.shipLoading = true;
  getOnce(runPath(state.runId, '/ship')).then(({ data }) => {
    if (detail !== state) return;
    state.ship = data;
    renderShip(state);
  }).catch((err) => {
    if (detail !== state) return;
    if (err.status) state.shipError = `Couldn't load the Ship area: ${err.message}`;
    renderShip(state);
  }).finally(() => { state.shipLoading = false; });
}

function renderShip(state) {
  const { run, ship } = state;
  const section = $('ship');
  if (!run || isLive(run)) { setHidden(section, true); return; }
  loadShip(state);
  if (!ship && !state.shipError) { setHidden(section, true); return; }
  setHidden(section, false);
  const files = ship && Array.isArray(ship.files) ? ship.files : [];
  const shipState = ship ? ship.state || '' : '';
  setText($('ship-when'), ship && ship.shippedAt ? shortDate(ship.shippedAt) : '');
  const confirm = state.shipConfirm;
  const sig = [shipState, ship && ship.branch, files.map((f) => `${f.kind}:${f.path}`).join(','), state.shipBusy,
    confirm ? `${confirm.action}|${confirm.text}|${confirm.server}` : '', state.shipError, ship && ship.note].join('|');
  const hadFocus = $('ship-body').contains(document.activeElement);
  const rebuilt = $('ship-body').dataset.sig !== sig;
  renderInto($('ship-body'), sig, () => shipBody(state, ship, files, shipState));
  // A rebuild drops the focused button: a question takes focus (on Cancel, the safe answer);
  // otherwise focus goes back to the area's first control.
  if (rebuilt && (hadFocus || confirm) && !state.shipBusy) {
    const target = confirm ? $('ship-confirm-no') : $('ship-body').querySelector('button, a');
    if (target) target.focus({ preventScroll: true });
  }
}

function shipBody(state, ship, files, shipState) {
  const { run } = state;
  const folder = baseName(run.workingDir);
  const nodes = [];
  if (shipState === 'kept') {
    nodes.push(h('p', { class: 'ship-state' }, icon('check'), h('span', {}, 'Kept on branch ', h('code', {}, ship.branch),
      `. You're now on it in ${folder}; the folder was on `, h('code', {}, ship.baseBranch), ' before.')));
  } else if (shipState === 'discarded') {
    nodes.push(h('p', { class: 'ship-state' }, icon('dash'), h('span', {}, ship.branch
      ? ['Discarded. The folder is back on ', h('code', {}, ship.baseBranch), ' and the branch ', h('code', {}, ship.branch), ' is deleted.']
      : `Discarded. The task's files in ${folder} are back as they were before the task.`)));
  } else if (ship) {
    nodes.push(h('p', { class: 'ship-state' }, icon('info'), h('span', {}, files.length
      ? `Not kept yet. The changes are in ${folder}, not committed.`
      : 'Nothing to ship: the task did not change any file.')));
  }
  if (ship && ship.note) nodes.push(h('p', { class: 'muted' }, ship.note));

  if (files.length) {
    const created = files.filter((f) => f.kind === 'created').length;
    const counts = [files.length - created ? `${plural(files.length - created, 'file')} changed` : '',
      created ? `${plural(created, 'file')} created` : ''].filter(Boolean).join(', ');
    nodes.push(h('p', { class: 'ship-sum' }, `What changed: ${counts}. `,
      h('a', { href: hashFor({ project: app.scope, task: run.runId, tab: 'changes' }) }, 'See the diff')));
    nodes.push(h('ul', { class: 'ship-files', 'aria-label': 'Files this task changed or created' }, files.map((f) => h('li', {},
      h('span', { class: `chip${f.kind === 'created' ? ' s-ok' : ''}` }, f.kind === 'created' ? 'Created' : 'Changed'),
      h('span', { class: 'path' }, f.path)))));
  }

  if (shipState === 'kept') {
    nodes.push(h('div', { class: 'ship-next' }, h('p', { class: 'faint' }, 'Publish it with your own git and gh (AQueen never pushes):'),
      shipCommand(ship.pushCommand, 'Copy push command'), shipCommand(ship.pullRequestCommand, 'Copy PR command')));
  }

  if (state.shipError) nodes.push(h('p', { class: 'err ship-err', role: 'alert' }, state.shipError));

  const confirm = state.shipConfirm;
  if (confirm) {
    nodes.push(h('div', { class: 'ship-confirm', role: 'group', 'aria-label': confirm.title },
      h('p', { class: 't' }, confirm.title), h('p', {}, confirm.text),
      h('div', { class: 'row' },
        h('button', { type: 'button', id: 'ship-confirm-no', class: 'btn btn-ghost btn-sm', disabled: state.shipBusy, onclick: () => closeShipConfirm(state) }, 'Cancel'),
        h('button', { type: 'button', 'data-ship-yes': true, class: `btn ${confirm.action === 'discard' ? 'btn-danger' : 'btn-primary'} btn-sm`,
          disabled: state.shipBusy, onclick: () => shipAction(state, confirm.action, confirm.server) }, confirm.yes))));
  } else if (ship && shipState !== 'discarded' && (files.length || shipState === 'kept')) {
    const actions = [];
    if (!shipState) {
      actions.push(h('button', { type: 'button', class: 'btn btn-primary', disabled: state.shipBusy,
        onclick: () => shipAction(state, 'keep', false) }, icon('check'), state.shipBusy ? 'Keeping…' : 'Keep on a new branch'));
    }
    actions.push(h('button', { type: 'button', class: 'btn btn-secondary', disabled: state.shipBusy,
      onclick: () => openShipConfirm(state, 'discard') }, shipState === 'kept' ? `Discard (back to ${ship.baseBranch})` : 'Discard'));
    nodes.push(h('div', { class: 'row ship-actions' }, actions));
    if (!shipState) {
      nodes.push(h('p', { class: 'faint' }, 'Keep commits only these files on a new branch named after the task and switches the folder to it. Your other uncommitted changes stay as they are.'));
    }
  }
  return nodes;
}

function shipCommand(command, label) {
  return h('div', { class: 'ship-cmd' }, h('code', {}, command), copyButton(command, label, 'Copied command'));
}

// Discard always asks once here first; the server may ask a second, specific question.
function openShipConfirm(state, action) {
  const ship = state.ship || {};
  const files = Array.isArray(ship.files) ? ship.files : [];
  const created = files.filter((f) => f.kind === 'created').length;
  const folder = baseName(state.run.workingDir);
  state.shipError = '';
  state.shipConfirm = ship.state === 'kept'
    ? { action, server: false, title: `Discard this task and go back to ${ship.baseBranch}?`,
      text: `${folder} switches back to ${ship.baseBranch} and the branch ${ship.branch} is deleted.`, yes: 'Discard' }
    : { action, server: false, title: "Undo the task's changes?",
      text: [
        files.length - created ? `${plural(files.length - created, 'changed file')} in ${folder} ${files.length - created === 1 ? 'goes' : 'go'} back to how ${files.length - created === 1 ? 'it was' : 'they were'} before the task.` : '',
        created ? `${plural(created, 'file')} the task created ${created === 1 ? 'is' : 'are'} deleted.` : '',
        'Your other changes are not touched.',
      ].filter(Boolean).join(' '),
      yes: 'Discard' };
  renderShip(state);
}

function closeShipConfirm(state) {
  state.shipConfirm = null;
  renderShip(state);
}

// serverConfirmed: the owner said yes to the server's own question (409 ERRRUN018).
async function shipAction(state, action, serverConfirmed) {
  if (state.shipBusy) return;
  state.shipBusy = true;
  state.shipError = '';
  renderShip(state);
  try {
    const { data } = await api(runPath(state.runId, `/${action}`), { method: 'POST', body: JSON.stringify({ confirm: Boolean(serverConfirmed) }) });
    if (detail !== state) return;
    state.ship = data;
    state.shipConfirm = null;
    state.run.shipState = data.state;
    state.run.shipBranch = data.branch;
    state.run.shipBaseBranch = data.baseBranch;
    state.run.shippedAt = data.shippedAt;
    announce(data.state === 'kept' ? `Kept on branch ${data.branch}` : 'Task discarded');
  } catch (err) {
    if (detail !== state) return;
    if (err.code === 'ERRRUN018') {
      state.shipConfirm = { action, server: true, title: action === 'keep' ? 'Keep these changes too?' : 'Discard anyway?', text: err.message,
        yes: action === 'keep' ? 'Keep anyway' : 'Discard anyway' };
    } else {
      state.shipConfirm = null;
      state.shipError = err.status ? `${action === 'keep' ? "Couldn't keep" : "Couldn't discard"}: ${err.message}` : '';
    }
  } finally {
    state.shipBusy = false;
  }
  if (detail !== state) return;
  renderHeader(state);
  renderShip(state);
  renderChanges(state);
}

// ---- verdict ----

function renderVerdict(state) {
  const { acceptance, run } = state;
  const outcome = run.outcome;
  const stage = currentStage(run, state.progress);
  const key = statusKey(run);
  const files = state.diff && Array.isArray(state.diff.entries) ? state.diff.entries.length : null;
  const sig = JSON.stringify([acceptance, outcome, run.status, run.mode, stage, run.error, key, files,
    state.contract && state.contract.criteria && state.contract.criteria.length]);
  renderInto($('verdict'), sig, () => {
    const panel = (...kids) => h('div', { class: 'panel' }, ...kids);
    if (isLive(run)) {
      const judging = stage && own(STAGES, stage).phase === 'judge';
      return panel(emptyState('clock', judging ? 'Being judged now' : 'No verdict yet',
        judging ? 'The Critic is reviewing the change. The verdict appears here when it finishes.'
          : isBaseline(run) ? 'Baseline tasks are not judged.' : 'Judging starts after Verify.'));
    }
    if (isBaseline(run)) {
      // A baseline outcome carries a placeholder critic "pass": nothing was reviewed.
      return h('div', { class: 'panel verdict-hero' },
        h('span', { class: 'big s-stop' }, icon('dash')),
        h('div', {}, h('h2', {}, 'Not reviewed (baseline)'),
          h('p', {}, 'Baseline tasks run without the Critic and Grader, so there is no verdict.')));
    }
    const notes = [];
    if (outcome && outcome.criticNotes) notes.push(noteCard('Critic', outcome.criticVerdict, outcome.criticNotes));
    if (outcome && outcome.semanticGradeNotes) notes.push(noteCard('Grader', outcome.semanticGrade, outcome.semanticGradeNotes));
    const notesBlock = notes.length ? h('div', { class: 'notes' }, notes) : null;
    if (!acceptance) {
      if (key === 'succeeded') {
        return [h('div', { class: 'panel verdict-hero' }, h('span', { class: 'big s-ok' }, icon('check')),
          h('div', {}, h('h2', {}, 'Succeeded'), h('p', {}, explain(state).why))), notesBlock];
      }
      const text = key === 'interrupted' ? 'It was interrupted before it was judged.'
        : key === 'failed' ? 'It failed before it was judged.'
          : key === 'stopped' ? 'It stopped before it was judged.' : 'No verdict was recorded for this task.';
      return [panel(emptyState('dash', 'No verdict', text)), notesBlock];
    }
    const s = own(STATUS, key);
    const l1 = acceptance.gateL1;
    const l2 = acceptance.gateL2;
    const scored = Boolean(l2) && typeof l2.score === 'number';
    const titles = { accepted: 'Accepted', nochange: 'Not accepted: no files changed', rejected: 'Not accepted', review: 'Needs review' };
    let sentence = explain(state).why;
    if (key === 'nochange') {
      const judged = scored ? ` and the judges scored ${l2.score.toFixed(2)} (needs ${Number(l2.threshold).toFixed(2)})` : '';
      sentence = `${checksPassedText(l1 ? l1.criteriaTotal : 0)}${judged}, but the Ant made no edit, so there was nothing to accept.`;
    }
    const blocks = [h('div', { class: 'panel verdict-hero' },
      h('span', { class: `big s-${s.cls}` }, icon(s.icon)),
      h('div', {}, h('h2', {}, own(titles, key) || s.label), h('p', {}, sentence)))];

    const gates = [];
    if (l1) gates.push(gateCard('Checks', `${l1.criteriaPassed} of ${l1.criteriaTotal}`, 'passed', String(l1.status) === 'pass'));
    if (scored) gates.push(scoreCard(l2.score, Number(l2.threshold), l2.judges || []));
    else if (l2) gates.push(gateCard('Judges', capitalize(l2.status), String(l2.status) === 'skipped' ? 'by the Light lane' : '', String(l2.status) === 'skipped' ? 'none' : String(l2.status) === 'pass'));
    // The evidence rule: an accepted task must have changed at least one file.
    const changed = files !== null ? files > 0 : acceptance.evidencePresent !== false;
    gates.push(gateCard('Changes', changed ? (files ? plural(files, 'file') : 'Files') : 'None',
      changed ? 'edited' : 'needs at least 1 edited file', changed ? true : 'none'));
    blocks.push(h('div', { class: 'gates gates-flush g3' }, gates));
    const judgedPanel = judgedCriteriaPanel(state);
    if (judgedPanel) blocks.push(judgedPanel);
    blocks.push(notesBlock);
    return blocks;
  });
}

// AB#876: the prose-only criteria of a feature run, apart from the machine-proven checks. The
// judges' score can only reject: a met one never accepted the task on its own.
function judgedCriteriaPanel(state) {
  const l2 = state.acceptance && state.acceptance.gateL2;
  const list = l2 && Array.isArray(l2.criteria) ? l2.criteria : [];
  if (!list.length) return null;
  const contracted = state.contract && Array.isArray(state.contract.criteria) ? state.contract.criteria : [];
  const describe = (id) => (contracted.find((c) => c.id === id) || {}).description || id;
  return h('section', { class: 'panel judged' },
    h('h3', {}, 'Judged, not machine-proven'),
    h('p', { class: 'faint' }, 'No test proves these. The judges scored each one; a score under the bar rejects the task, and a score over it never accepts it alone.'),
    h('ul', { class: 'checks' }, list.map((c) => h('li', { class: 'check' },
      h('span', { class: c.met ? 'faint' : 'c-fail' }, icon(c.met ? 'dash' : 'x')),
      h('div', {}, h('div', { class: 'd' }, describe(c.criterionId)),
        h('div', { class: 'k' }, h('span', { class: `r ${c.met ? 'faint' : 'c-fail'}` }, judgedText(c, l2.threshold))))))));
}

function gateCard(title, value, small, pass) {
  return h('section', { class: 'panel gate' }, h('div', { class: 'gh' }, h('h3', {}, title), passBadge(pass)),
    h('div', { class: 'gv num' }, value, ' ', small ? h('small', {}, small) : null));
}

function scoreCard(score, threshold, judges) {
  const pass = score >= threshold;
  const pct = (v) => `${Math.round(Math.min(1, Math.max(0, v)) * 100)}%`;
  const bar = h('div', {
    class: `score${pass ? '' : ' low'}`, role: 'img',
    'aria-label': `Score ${score.toFixed(2)} of 1, threshold ${threshold.toFixed(2)}`,
  }, h('span', {}), h('span', { class: 'th' }));
  bar.style.setProperty('--score', pct(score));
  bar.style.setProperty('--bar', pct(threshold));
  return h('section', { class: 'panel gate' },
    h('div', { class: 'gh' }, h('h3', {}, 'Judges'), passBadge(pass)),
    h('div', { class: 'gv num' }, score.toFixed(2), ' ', h('small', {}, `score, needs ${threshold.toFixed(2)}`)),
    bar,
    h('div', { class: 'score-legend' }, h('span', {}, '0'), h('span', {}, `bar ${threshold.toFixed(2)}`), h('span', {}, '1')),
    judges.length ? h('p', { class: 'faint judges' }, judges
      .map((j) => `${j.judgeId === 'critic-primary' ? 'Critic' : j.judgeId} ${Number(j.score).toFixed(2)}`).join(' · ')) : null);
}

function noteCard(title, verdict, text) {
  const v = String(verdict || '').toLowerCase();
  return h('section', { class: 'panel note' },
    h('h3', {}, `${title} says`, v ? passBadge(v === 'pass') : null),
    h('p', {}, codeText(text)));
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
  $('recent-dirs').replaceChildren(...readRecentDirs().map((dir) => h('option', { value: dir })));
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

function selectedProjectValue() {
  const checked = $('task-project').querySelector('input[name="project"]:checked');
  return checked ? checked.value : '';
}

// The finished task the open dialog follows up on (Follow up), else null.
let taskFollows = null;
// The open dialog's last submission: { sig, key, unconfirmed }. A retry of the same request
// reuses its Idempotency-Key, so the server returns the task it already started.
let startDraft = null;
let startBusy = false;

// New task: Project (radio cards) + Goal, with mode / Telegram under "Limits and mode".
// Falls back to a folder field when the host has no projects API, or when the owner
// picks "Another folder".
// New task opens blank every time (only the scope's project, or the only project,
// preselected); Run again opens prefilled from the task it copies, and so does Edit goal and
// start again (AB#905), titled New task; Follow up (AB#857)
// opens on the task's project or folder with an empty goal. Escape / Cancel discard
// any draft.
function openTaskDialog(prefill, followUp = false, editGoal = false) {
  const run = prefill && prefill.runId ? prefill : null;
  taskFollows = run && followUp ? run : null;
  startDraft = null;
  app.dirtyCheck = { projectId: null, value: null };
  setStartBusy(false);
  setStartStatus('');
  showError($('start-error'), '');
  showError($('working-dir-error'), '');
  showError($('task-kind-error'), '');
  setAttr($('working-dir'), 'aria-invalid', null);
  setText($('task-dialog-title'), taskFollows ? 'Follow up' : run && !editGoal ? 'Run again' : 'New task');
  const supported = app.projectsSupported === true;
  const projects = visibleProjects();
  const runProject = run && run.projectId && projects.some((p) => p.projectId === run.projectId) ? run.projectId : null;
  // A task whose project was archived since: neither its folder nor its chat is reused.
  const projectGone = Boolean(run && run.projectId && !runProject && supported);
  const archived = projectGone && app.projects.some((p) => p.projectId === run.projectId && p.archived);
  setHidden($('prefill-note'), !run);
  if (run) {
    const verb = notResumable(run) ? 'was interrupted' : run.status === 'failed' ? 'failed' : run.status === 'stopped' ? 'stopped' : 'finished';
    const gone = projectGone ? ` ${archived ? 'Its project was archived' : 'Its project no longer exists'}, so choose a project or a folder.` : '';
    if (taskFollows) {
      const left = leftChanges(run);
      const changes = left === true ? ' Its changes are still in the folder.' : left === false ? ' It left no changes in the folder.' : '';
      renderInto($('prefill-note'), `follow|${run.runId}|${changes}|${gone}`, () => [icon('followup'),
        h('span', {}, `Follows up on \u201c${snippet(run.goal, 60)}\u201d (task ${shortTaskId(run.runId)}).${changes}${gone}`)]);
    } else {
      renderInto($('prefill-note'), `${run.runId}|${gone}|${editGoal}`, () => [icon('retry'),
        h('span', {}, `${sentence(`Copied from the task that ${verb} at ${when(run.completedAt || run.createdAt)}`)}${gone} ${editGoal ? 'Edit the goal, then start.' : 'Change anything before you start.'}`)]);
    }
  }
  const picker = $('task-project');
  setHidden(picker, !supported);
  if (supported) {
    let preferred;
    if (run) preferred = runProject || (projectGone ? '' : OTHER_FOLDER);
    else if (app.scope && projects.some((p) => p.projectId === app.scope)) preferred = app.scope;
    else if (projects.length === 1) preferred = projects[0].projectId;
    else preferred = projects.length ? '' : OTHER_FOLDER;
    const option = (value, name, folderText, folderTitle, activity) => h('label', { class: 'pick-opt' },
      h('input', { type: 'radio', name: 'project', value, checked: value === preferred }),
      h('span', { class: 'n' }, name),
      h('span', { class: 'd', title: folderTitle ? displayPath(folderTitle) : null }, folderText),
      activity);
    picker.replaceChildren(
      h('legend', {}, 'Project'),
      ...projects.map((p) => {
        const active = app.runs.some((r) => r.projectId) ? app.runs.filter((r) => r.projectId === p.projectId && isActive(r)).length
          : Number(p.activeTaskCount) || 0;
        return option(p.projectId, p.name, baseName(p.workingDir), p.workingDir,
          active ? h('span', { class: 'a' }, `${active} active`) : h('span', { class: 'd' }, 'idle'));
      }),
      option(OTHER_FOLDER, 'Another folder', 'for this task only', null, null));
  }
  const project = runProject ? projectById(runProject) : null;
  $('goal').value = run && !taskFollows ? run.goal || '' : '';
  $('working-dir').value = run && !runProject && !projectGone ? run.workingDir || '' : '';
  // The mode is prefilled only where it differs from the default the task would get anyway.
  const defaultMode = project ? project.defaultRunMode : 'governed';
  $('run-mode').value = run && own(MODES, run.mode) && run.mode !== defaultMode ? run.mode : '';
  setKind(run ? run.kind : 'fix-bug');
  // A task's chat is reused only for a folder task; a project's task takes the project's
  // current chat, which is the default when the field is empty.
  $('channel-id').value = run && !run.projectId && run.channelId ? run.channelId : '';
  $('task-dialog').querySelector('details.more').open = Boolean(run && ($('run-mode').value || $('channel-id').value));
  syncTaskDialog();
  openDialog($('task-dialog'), supported || run ? $('goal') : $('working-dir'));
  loadTaskLimits();
}

// The limits a task started now gets, read once a minute at most. A hint only: on
// failure the line stays hidden.
async function loadTaskLimits() {
  if (!app.limits || Date.now() - app.limitsAt > LIMITS_POLL_MS) {
    try {
      const { data } = await api('/api/system/limits');
      app.limits = data;
      app.limitsAt = Date.now();
    } catch {
      // Older host, or offline: the dialog works without the line.
    }
  }
  if ($('task-dialog').open) syncTaskDialog();
}

function minutesText(ms) {
  if (!Number.isFinite(ms) || ms <= 0) return '';
  const minutes = Math.round(ms / 60000);
  return minutes >= 1 && minutes < 60 ? `${minutes} min` : limitDur(ms);
}

function limitsText(mode) {
  const limits = app.limits;
  if (!limits || !Array.isArray(limits.modes)) return '';
  const forMode = limits.modes.find((m) => m.mode === mode) || null;
  const cost = money(limits.costBudget);
  const time = minutesText(parseIsoDuration(limits.timeout));
  const parts = [cost ? `up to ${cost}` : '', time ? `${time} of agent time` : '', forMode && forMode.maxSteps ? plural(forMode.maxSteps, 'step') : ''];
  const shown = parts.filter(Boolean);
  if (!shown.length) return '';
  const typical = forMode && forMode.typicalCost && forMode.typicalCostSampleSize
    ? ` Usually about ${money(forMode.typicalCost)} (the median of the last ${forMode.typicalCostSampleSize} ${modeLabel(mode)} tasks).` : '';
  return `Limits: ${shown.join(' \u00b7 ')}.${typical}`;
}

// Whether the chosen project's folder has uncommitted changes, asked once per project
// per dialog. Unknown (null) shows nothing.
async function checkUncommitted(projectId) {
  app.dirtyCheck = { projectId, value: null };
  let value = null;
  try {
    const { data } = await api(`/api/projects/${encodeURIComponent(projectId)}/working-tree`);
    value = data ? data.hasUncommittedChanges : null;
  } catch {
    value = null;
  }
  if (app.dirtyCheck.projectId !== projectId) return;
  app.dirtyCheck = { projectId, value };
  if ($('task-dialog').open) syncTaskDialog();
}

const MODE_HINTS = {
  governed: 'Governed: checked by the Critic and Grader.',
  a_prime: 'Baseline: no review — for comparison.',
};

function syncTaskDialog() {
  const supported = app.projectsSupported === true;
  const value = selectedProjectValue();
  const project = supported && value !== OTHER_FOLDER ? projectById(value) : null;
  // With projects available, the folder field is only for "Another folder".
  setHidden($('folder-field'), supported ? value !== OTHER_FOLDER : false);
  if (project) { showError($('working-dir-error'), ''); setAttr($('working-dir'), 'aria-invalid', null); }
  setText($('run-mode-default'), project
    ? `Project default (${modeLabel(project.defaultRunMode)})`
    : `Default (${modeLabel('governed')})`);
  const mode = $('run-mode').value || (project ? project.defaultRunMode : 'governed');
  setText($('run-mode-hint'), own(MODE_HINTS, mode) || MODE_HINTS.governed);
  setHidden($('task-kind'), !featureTasksOn());
  $('channel-id').placeholder = project && project.channelId ? project.channelId : '';
  setText($('channel-hint'), project && project.channelId
    ? `Where progress and questions go. Leave empty to use the project's chat (${project.channelId}).`
    : 'Where progress and questions go: the task gets its own Telegram topic.');
  const limits = limitsText(mode);
  setText($('task-limits'), limits);
  setHidden($('task-limits'), !limits);
  if (project && app.dirtyCheck.projectId !== project.projectId) checkUncommitted(project.projectId);
  const dirty = Boolean(project) && app.dirtyCheck.projectId === project.projectId && app.dirtyCheck.value === true;
  setHidden($('task-dirty'), !dirty);
  if (dirty) {
    renderInto($('task-dirty'), 'dirty', () => [icon('info'),
      h('span', {}, 'This folder has uncommitted changes. The task will work on top of them.')]);
  }
}

function setStartBusy(busy, label) {
  startBusy = busy;
  $('start-button').disabled = busy;
  setText($('start-button'), label || (startDraft && startDraft.unconfirmed ? 'Retry start' : 'Start task'));
}

function setStartStatus(text) {
  setText($('start-status'), text);
  setHidden($('start-status'), !text);
}

function newStartKey() {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}

const sleep = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

// After a start the server never confirmed: the task it started with this key, if any.
async function findStartedTask(key) {
  for (let attempt = 0; attempt < START_LOOKUP_ATTEMPTS; attempt += 1) {
    if (attempt) await sleep(START_LOOKUP_GAP_MS);
    if (!$('task-dialog').open) return null;
    try {
      const { data } = await api(`/api/runs/by-key/${encodeURIComponent(key)}`);
      if (data && data.runId) return data.runId;
    } catch (err) {
      if (err.status !== 404 && err.status !== undefined) return null;
    }
  }
  return null;
}

async function onStart(event) {
  event.preventDefault();
  if (startBusy) return;
  const supported = app.projectsSupported === true;
  const projectValue = selectedProjectValue();
  const useProject = supported && projectValue && projectValue !== OTHER_FOLDER;
  const goal = $('goal').value.trim();
  const workingDir = $('working-dir').value.trim();
  showError($('start-error'), '');
  setStartStatus('');
  showError($('working-dir-error'), '');
  showError($('task-kind-error'), '');
  setAttr($('working-dir'), 'aria-invalid', null);
  if (supported && !projectValue) {
    showError($('start-error'), 'Choose a project, or Another folder.');
    const firstOption = $('task-project').querySelector('input[name="project"]');
    if (firstOption) firstOption.focus();
    return;
  }
  if (!useProject && !workingDir) {
    fieldError($('working-dir-error'), $('working-dir'), 'Choose the folder to work in.');
    $('working-dir').focus();
    return;
  }
  if (!goal) { showError($('start-error'), 'Describe the goal.'); $('goal').focus(); return; }

  const request = { goal };
  if (useProject) request.projectId = projectValue;
  else request.workingDir = workingDir;
  const mode = $('run-mode').value;
  if (mode) request.runMode = mode;
  else if (!useProject) request.runMode = 'governed';
  const channelId = $('channel-id').value.trim();
  if (channelId) request.channelId = channelId;
  if (taskFollows) request.followsRunId = taskFollows.runId;
  if (featureTasksOn()) request.kind = selectedKind();

  // AB#857: one Idempotency-Key per request: pressing Start again for the same request
  // (after a timeout) can't start it twice. Changing the request starts a new one.
  const body = JSON.stringify(request);
  if (!startDraft || startDraft.sig !== body) startDraft = { sig: body, key: newStartKey(), unconfirmed: false };
  const { key } = startDraft;
  const started = async (runId) => {
    if (!useProject) rememberDir(workingDir);
    $('goal').value = '';
    $('channel-id').value = '';
    $('run-mode').value = '';
    setKind('fix-bug');
    startDraft = null;
    taskFollows = null;
    setStartStatus('');
    closeDialog($('task-dialog'));
    dialogReturnFocus = null;
    announce('Task started');
    await refreshList();
    if (runId) navigate({ project: useProject ? projectValue : app.scope, task: runId });
  };

  setStartBusy(true, 'Starting\u2026');
  try {
    const { data: accepted } = await api('/api/runs', {
      method: 'POST', body, headers: { 'Idempotency-Key': key }, timeoutMs: START_TIMEOUT_MS,
    });
    await started(accepted && accepted.runId);
  } catch (err) {
    if (err.status === undefined) {
      // No answer (timeout, dropped connection): the start may well have gone through.
      startDraft.unconfirmed = true;
      setStartBusy(true, 'Checking\u2026');
      setStartStatus('AQueen hasn\u2019t confirmed the start yet. Checking whether the task started\u2026');
      const runId = await findStartedTask(key);
      if (runId) {
        await started(runId);
        return;
      }
      setStartStatus('AQueen hasn\u2019t confirmed this start, so it may still be starting. Retry start is safe: it can\u2019t start the task twice.');
    } else if (err.code === 'ERRRUN009') {
      startDraft = null;
      showError($('start-error'), 'This start can\u2019t be repeated any more. Press Start task to start it as a new task.');
    } else if (err.code === 'ERRRUN028' && !$('task-kind').hidden) {
      // AB#884, AB#829: a folder without a test project (either kind, Governed); the reason goes by the kind choice.
      startDraft.unconfirmed = false;
      showError($('task-kind-error'), capitalize(err.message));
      if (!$('task-kind-error').querySelector('svg')) $('task-kind-error').prepend(icon('alert'));
    } else {
      startDraft.unconfirmed = false;
      const friendly = friendlyApiError(err);
      if (friendly.field === 'folder' && !useProject) {
        fieldError($('working-dir-error'), $('working-dir'), friendly.text);
        $('working-dir').focus();
      } else {
        showError($('start-error'), `Couldn't start the task: ${friendly.text}`);
      }
    }
  } finally {
    setStartBusy(false);
  }
}

function clearProjectErrors() {
  ['project-error', 'project-name-error', 'project-folder-error', 'project-channel-error'].forEach((id) => showError($(id), ''));
  ['project-name', 'project-folder', 'project-channel'].forEach((id) => setAttr($(id), 'aria-invalid', null));
}

// Optional prefill ({ name, folder }) for "Save as project" on a folder task.
let projectEditing = null; // the project the dialog edits; null for a new project

// New project (optionally prefilled { name, folder } by "Save as project"), or Edit
// project when `project` is given: the same fields, plus Archive project.
function openProjectDialog(prefill, project) {
  projectEditing = project || null;
  const editing = Boolean(projectEditing);
  clearProjectErrors();
  setHidden($('archive-confirm'), true);
  setHidden($('archive-blocked'), true);
  $('project-button').disabled = false;
  $('archive-button').disabled = false;
  setText($('project-dialog-title'), editing ? 'Edit project' : 'New project');
  setText($('project-button'), editing ? 'Save changes' : 'Add project');
  setText($('project-folder-hint'), editing
    ? 'Agents can only read and change files inside this folder. Tasks already run keep their folder.'
    : 'Agents can only read and change files inside this folder.');
  setHidden($('archive-button'), !editing);
  const pre = prefill && typeof prefill.folder === 'string' ? prefill : null;
  $('project-name').value = editing ? projectEditing.name : (pre && pre.name) || '';
  $('project-folder').value = editing ? projectEditing.workingDir : pre ? pre.folder : '';
  $('project-mode').value = editing && own(MODES, projectEditing.defaultRunMode) ? projectEditing.defaultRunMode : 'governed';
  $('project-risk').value = editing && own(RISK_HINTS, projectEditing.defaultRiskHint) ? projectEditing.defaultRiskHint : '';
  $('project-channel').value = editing ? projectEditing.channelId || '' : '';
  syncProjectDialog();
  openDialog($('project-dialog'), $('project-name'));
}

function openArchiveConfirm() {
  if (!projectEditing) return;
  clearProjectErrors();
  setText($('archive-title'), `Archive ${projectEditing.name}?`);
  setHidden($('archive-blocked'), true);
  setHidden($('archive-confirm'), false);
  $('project-button').disabled = true;
  setHidden($('archive-button'), true);
  $('archive-keep').focus();
}

function closeArchiveConfirm() {
  setHidden($('archive-confirm'), true);
  setHidden($('archive-blocked'), true);
  $('project-button').disabled = false;
  setHidden($('archive-button'), false);
  $('archive-button').focus();
}

async function onArchiveConfirmed() {
  const project = projectEditing;
  if (!project) return;
  $('archive-yes').disabled = true;
  try {
    await api(`/api/projects/${encodeURIComponent(project.projectId)}`, { method: 'DELETE' });
    closeDialog($('project-dialog'));
    dialogReturnFocus = null;
    app.projectsCheckedAt = 0;
    await refreshProjects();
    announce(`${project.name} archived`);
    navigate({});
  } catch (err) {
    if (err.status === 409) {
      showArchiveBlocked(project, err.message);
    } else {
      closeArchiveConfirm();
      showError($('project-error'), `Couldn't archive the project: ${capitalize(err.message)}`);
    }
  } finally {
    $('archive-yes').disabled = false;
  }
}

// DELETE refuses while the project has active tasks: say how many and link each one.
function showArchiveBlocked(project, message) {
  const live = app.runs.filter((r) => r.projectId === project.projectId && isLive(r));
  const counted = /has (\d+) pending or running/.exec(String(message || ''));
  const n = counted ? Number(counted[1]) : live.length;
  setText($('archive-blocked-title'), `${project.name} has ${plural(n, 'task')} running`);
  setText($('archive-blocked-text'), n === 1
    ? 'Stop it or wait for it to finish, then archive the project.'
    : 'Stop them or wait for them to finish, then archive the project.');
  $('archive-blocked-list').replaceChildren(...live.map((r) => h('li', {},
    h('a', { href: hashFor({ project: project.projectId, task: r.runId }), onclick: () => closeDialog($('project-dialog')) },
      snippet(r.goal, 80) || '(no goal)'))));
  setHidden($('archive-confirm'), true);
  setHidden($('archive-blocked'), false);
  $('archive-ok').focus();
}

function syncProjectDialog() {
  setText($('project-mode-hint'), own(MODE_HINTS, $('project-mode').value) || MODE_HINTS.governed);
}

function fieldError(node, input, message) {
  showError(node, message);
  if (!node.querySelector('svg')) node.prepend(icon('alert'));
  setAttr(input, 'aria-invalid', 'true');
}

// ERRRUN004 reads "workingDir is outside the allowed roots: <dir> (allowed: A; B)".
function outsideRootsText(message) {
  const match = /\(allowed:\s*([^)]*)\)/.exec(String(message || ''));
  const roots = match ? match[1].split(';').map((r) => r.trim()).filter(Boolean) : [];
  return roots.length
    ? `This folder is outside the allowed roots. Pick a folder inside ${roots.join(' or ')}.`
    : 'This folder is outside the allowed roots.';
}



async function onSaveProject(event) {
  event.preventDefault();
  clearProjectErrors();
  const editing = projectEditing;
  const name = $('project-name').value.trim();
  const workingDir = $('project-folder').value.trim();
  if (!name) fieldError($('project-name-error'), $('project-name'), 'Give the project a name.');
  if (!workingDir) fieldError($('project-folder-error'), $('project-folder'), 'Choose the project folder.');
  if (!name || !workingDir) { (name ? $('project-folder') : $('project-name')).focus(); return; }

  const riskHint = $('project-risk').value;
  const request = { name, workingDir, defaultRunMode: $('project-mode').value, defaultRiskHint: own(RISK_HINTS, riskHint) ? riskHint : null };
  const channelId = $('project-channel').value.trim();
  if (channelId) request.channelId = channelId;

  $('project-button').disabled = true;
  try {
    const { data } = editing
      ? await api(`/api/projects/${encodeURIComponent(editing.projectId)}`, { method: 'PUT', body: JSON.stringify(request) })
      : await api('/api/projects', { method: 'POST', body: JSON.stringify(request) });
    closeDialog($('project-dialog'));
    dialogReturnFocus = null;
    app.projectsCheckedAt = 0;
    await refreshProjects();
    renderAll();
    if (editing) {
      $('main').focus({ preventScroll: true });
    } else {
      announce('Project added');
      if (data && data.projectId) navigate({ project: data.projectId });
    }
  } catch (err) {
    const friendly = friendlyApiError(err);
    const targets = {
      folder: ['project-folder-error', 'project-folder'],
      name: ['project-name-error', 'project-name'],
      channel: ['project-channel-error', 'project-channel'],
    }[friendly.field];
    if (targets) {
      fieldError($(targets[0]), $(targets[1]), friendly.text);
      $(targets[1]).focus();
    } else {
      showError($('project-error'), `Couldn't ${editing ? 'save' : 'add'} the project: ${friendly.text}`);
    }
  } finally {
    $('project-button').disabled = false;
  }
}

// ---------- task actions ----------

let cancelArmedAt = 0;

// The confirming "Stop task" sits exactly where "Stop task" was; clicks in the first
// 400 ms after opening are ignored so a double click cannot confirm by accident.
// The stop confirm is a popover under Stop task, worded for what stopping means now.
function setCancelConfirm(open) {
  const run = detail && detail.run;
  if (open && run) {
    const queued = run.status === 'pending';
    const resuming = awaitingResume(run);
    const folder = baseName(run.workingDir);
    setText($('stop-h'), queued ? 'Remove from queue?' : 'Stop this task?');
    setText($('stop-d'), queued ? `It hasn't started. Nothing in ${folder} will change.`
      : resuming ? "It won't resume after the restart."
        : `Ant stops after the current step. Files it already edited stay changed in ${folder}.`);
    setText($('cancel-no'), queued ? 'Keep in queue' : resuming ? 'Keep waiting' : 'Keep running');
    setText($('cancel-yes'), queued ? 'Remove from queue' : 'Stop task');
    cancelArmedAt = Date.now();
  }
  setHidden($('cancel-confirm'), !open);
  setAttr($('cancel-button'), 'aria-expanded', open ? 'true' : 'false');
  $('task-actions').classList.toggle('has-pop', Boolean(open));
  const cancellable = detail && isStoppable(detail.run) && !app.cancelRequested.has(detail.runId);
  setHidden($('cancel-button'), !cancellable);
}

function closeCancelConfirm() {
  setCancelConfirm(false);
  if (!$('cancel-button').hidden) $('cancel-button').focus();
}

async function onCancelConfirmed() {
  const id = app.taskId;
  if (!id || Date.now() - cancelArmedAt < CONFIRM_GUARD_MS) return;
  const queued = Boolean(detail && detail.runId === id && detail.run && detail.run.status === 'pending');
  $('cancel-yes').disabled = true;
  try {
    const { data } = await api(runPath(id, '/cancel'), { method: 'POST' });
    if (!data || ACTIVE.has(data.status)) {
      app.cancelRequested.set(id, Date.now());
      saveSession();
      // A waiting task that resumed at that moment: show it live, so the header says Stopping.
      if (data && detail && detail.runId === id && awaitingResume(detail.run)) {
        detail.run.status = data.status;
        detail.run.error = null;
        detail.run.completedAt = null;
      }
    } else if (detail && detail.runId === id && detail.run) {
      // Already final: show it now; the refresh below brings the server's completedAt.
      detail.run.status = data.status;
      if (!detail.run.completedAt) detail.run.completedAt = new Date().toISOString();
      if (awaitingResume(detail.run)) detail.run.error = null;
      if (data.status === 'stopped') {
        detail.run.error = 'Stopped';
        detail.stopAnnounced = true;
        announce(queued ? 'Removed from the queue' : 'Task stopped');
      }
    }
    showError($('detail-error'), '');
    setCancelConfirm(false);
    if (detail && detail.runId === id && detail.run) renderHeader(detail);
    $('main').focus({ preventScroll: true });
    if (detail && detail.runId === id) scheduleDetail(0);
  } catch (err) {
    showError($('detail-error'), `Couldn't stop the task: ${err.message}`);
  } finally {
    $('cancel-yes').disabled = false;
  }
}

// ---------- responsive drawer ----------

function setDrawer(open) {
  document.body.classList.toggle('drawer-open', open);
  $('drawer-button').setAttribute('aria-expanded', String(open));
  setHidden($('scrim'), !open);
  syncDrawerInert();
  if (open) {
    const target = $('sidebar').querySelector('[aria-current="page"]') || $('drawer-close');
    if (target) target.focus();
  }
}

function syncDrawerInert() {
  const open = document.body.classList.contains('drawer-open');
  const closedDrawer = narrowLayout.matches && !open;
  $('sidebar').inert = closedDrawer;
  $('main').inert = narrowLayout.matches && open;
}

// ---------- wiring ----------

document.querySelectorAll('[data-icon-before]').forEach((node) => node.prepend(icon(node.dataset.iconBefore)));

$('start-form').addEventListener('submit', onStart);
$('project-form').addEventListener('submit', onSaveProject);
$('task-project').addEventListener('change', () => {
  showError($('start-error'), '');
  showError($('task-kind-error'), '');
  syncTaskDialog();
});
// A field's error clears as soon as the owner edits that field. An edited request is no
// longer a retry of the unconfirmed one (it gets its own key), so "Retry start" goes too.
// The no-test-project reason clears on a change of kind or folder, either of which can fix it.
$('start-form').addEventListener('input', (event) => {
  if (event.target === $('working-dir')) {
    showError($('working-dir-error'), '');
    setAttr($('working-dir'), 'aria-invalid', null);
  }
  if (event.target === $('working-dir') || event.target.name === 'kind') showError($('task-kind-error'), '');
  showError($('start-error'), '');
  if (startDraft && startDraft.unconfirmed && !startBusy) {
    startDraft.unconfirmed = false;
    setStartStatus('');
    setStartBusy(false);
  }
});
$('project-form').addEventListener('input', (event) => {
  const fields = { 'project-name': 'project-name-error', 'project-folder': 'project-folder-error', 'project-channel': 'project-channel-error' };
  const errorId = own(fields, event.target.id);
  if (errorId) {
    showError($(errorId), '');
    setAttr(event.target, 'aria-invalid', null);
  }
  showError($('project-error'), '');
});
$('run-mode').addEventListener('change', syncTaskDialog);
$('project-mode').addEventListener('change', syncProjectDialog);
$('goal-toggle').addEventListener('click', toggleGoal);
$('status-filters').addEventListener('click', (event) => {
  const chip = event.target.closest('[data-filter]');
  if (chip) setAllFilter(chip.dataset.filter);
});
$('project-filter').addEventListener('change', () => {
  app.allProject = $('project-filter').value;
  app.allLimit = ALL_PAGE;
  history.replaceState(null, '', allHash());
  renderAllTasks();
  refreshSideData().then(renderAllTasks);
});
$('all-search').addEventListener('input', onSearchInput);
$('all-search-clear').addEventListener('click', () => setAllQuery(''));
$('all-more').addEventListener('click', () => {
  app.allLimit += ALL_PAGE;
  renderAllTasks();
  refreshSideData().then(renderAllTasks);
});
$('new-task-button').addEventListener('click', () => openTaskDialog());
$('now-new-task').addEventListener('click', () => openTaskDialog());
$('run-again-button').addEventListener('click', () => { if (detail && detail.run) openTaskDialog(detail.run); });
$('edit-goal-button').addEventListener('click', () => { if (detail && detail.run) openTaskDialog(detail.run, false, true); });
$('follow-up-button').addEventListener('click', () => { if (detail && detail.run) openTaskDialog(detail.run, true); });
$('edit-project-button').addEventListener('click', () => {
  const project = app.scope ? projectById(app.scope) : null;
  if (project) openProjectDialog(null, project);
});
$('archive-button').addEventListener('click', openArchiveConfirm);
$('archive-keep').addEventListener('click', closeArchiveConfirm);
$('archive-yes').addEventListener('click', onArchiveConfirmed);
$('archive-ok').addEventListener('click', closeArchiveConfirm);
$('new-project-button').addEventListener('click', () => openProjectDialog());
$('start-cancel').addEventListener('click', () => closeDialog($('task-dialog')));
$('task-dialog-close').addEventListener('click', () => closeDialog($('task-dialog')));
$('project-cancel').addEventListener('click', () => closeDialog($('project-dialog')));
$('project-dialog-close').addEventListener('click', () => closeDialog($('project-dialog')));
$('task-dialog').addEventListener('close', restoreFocus);
$('project-dialog').addEventListener('close', restoreFocus);
$('answer').addEventListener('keydown', (event) => {
  if (event.key === 'Enter' && (event.ctrlKey || event.metaKey) && detail && detail.ask) { event.preventDefault(); sendAnswer(detail.ask); }
});
$('answer-form').addEventListener('submit', (event) => {
  event.preventDefault();
  if (detail && detail.ask) sendAnswer(detail.ask);
});
$('cancel-button').addEventListener('click', () => {
  if (!$('cancel-confirm').hidden) { closeCancelConfirm(); return; }
  setCancelConfirm(true);
  $('cancel-no').focus();
});
$('cancel-no').addEventListener('click', closeCancelConfirm);
$('cancel-confirm').addEventListener('keydown', (event) => {
  if (event.key !== 'Escape') return;
  event.preventDefault();
  event.stopPropagation();
  closeCancelConfirm();
});
$('cancel-yes').addEventListener('click', onCancelConfirmed);
$('tablist').addEventListener('click', (event) => {
  const tab = event.target.closest('[role="tab"]');
  if (tab) selectTab(tab.dataset.tab);
});
$('tablist').addEventListener('keydown', onTabKey);
$('drawer-button').addEventListener('click', () => setDrawer(!document.body.classList.contains('drawer-open')));
$('drawer-close').addEventListener('click', () => { setDrawer(false); $('drawer-button').focus(); });
$('scrim').addEventListener('click', () => { setDrawer(false); $('drawer-button').focus(); });
document.addEventListener('keydown', (event) => {
  if (event.key === 'Escape' && document.body.classList.contains('drawer-open')) {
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

loadSession();
renderRecentDirs();
syncDrawerInert();
applyRoute();
refreshList();
setInterval(refreshList, LIST_POLL_MS);
