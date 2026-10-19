// AQueen web UI v1 (AB#805). Plain ES module, no build step. Every piece of
// server-supplied text is rendered through textContent — never innerHTML.

const LIST_POLL_MS = 3000;
const DETAIL_POLL_MS = 2000;
const RECENT_DIRS_KEY = 'aqueen.recentDirs';
const RECENT_DIRS_MAX = 10;
const ACTIVE = new Set(['pending', 'running']);

const $ = (id) => document.getElementById(id);

let selectedRunId = null;
let detailTimer = null;
let detailGeneration = 0;

function el(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined && text !== null) node.textContent = String(text);
  if (className) node.className = className;
  return node;
}

function showError(node, message) {
  node.textContent = message || '';
  node.hidden = !message;
}

async function api(path, options = {}) {
  const response = await fetch(path, {
    headers: { 'Content-Type': 'application/json', Accept: 'application/json' },
    ...options,
  });
  const body = await response.text();
  let data = null;
  if (body) {
    try { data = JSON.parse(body); } catch { data = null; }
  }
  if (!response.ok) {
    throw new Error(errorMessage(data) || `${response.status} ${response.statusText}`);
  }
  return data;
}

function errorMessage(data) {
  if (!data) return '';
  if (data.message) return data.message;
  if (data.errors) return Object.values(data.errors).flat().join(' ');
  return data.title || '';
}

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
  const list = $('recent-dirs');
  list.replaceChildren(...readRecentDirs().map((dir) => {
    const option = document.createElement('option');
    option.value = dir;
    return option;
  }));
}

function formatTime(value) {
  if (!value) return '';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? String(value) : date.toLocaleString();
}

function snippet(text, max = 80) {
  const value = String(text || '').replace(/\s+/g, ' ').trim();
  return value.length > max ? `${value.slice(0, max - 1)}…` : value;
}

function displayStatus(run) {
  return run.status === 'running' && run.pendingQuestion ? 'awaiting input' : run.status;
}

function statusBadge(run) {
  const label = displayStatus(run);
  return el('span', label, `badge status-${label.replace(/\s+/g, '-')}`);
}

function resultText(run) {
  if (run.outcome && run.outcome.result) return run.outcome.result;
  return run.error || '';
}

async function refreshList() {
  try {
    const runs = await api('/api/runs');
    showError($('list-error'), '');
    renderList(Array.isArray(runs) ? runs : []);
  } catch (err) {
    showError($('list-error'), `Could not load runs: ${err.message}`);
  }
}

function renderList(runs) {
  const list = $('run-list');
  if (runs.length === 0) {
    list.replaceChildren(el('li', 'No runs yet.', 'muted'));
    return;
  }
  list.replaceChildren(...runs.map((run) => {
    const item = el('li');
    const button = el('button', null, 'run-item');
    button.type = 'button';
    if (run.runId === selectedRunId) button.classList.add('selected');
    button.addEventListener('click', () => { location.hash = `#/runs/${encodeURIComponent(run.runId)}`; });

    const top = el('div', null, 'run-top');
    top.append(statusBadge(run), el('span', formatTime(run.createdAt), 'muted'));
    button.append(top, el('div', snippet(run.goal), 'run-goal'));
    const result = resultText(run);
    if (result) button.append(el('div', result, 'muted'));
    item.append(button);
    return item;
  }));
}

function addSummaryRow(list, term, value, className) {
  if (value === undefined || value === null || value === '') return;
  const dd = value instanceof Node ? el('dd') : el('dd', value, className);
  if (value instanceof Node) dd.append(value);
  list.append(el('dt', term), dd);
}

function renderDetail(run, ledger) {
  $('detail-title').textContent = `Run ${run.runId}`;
  const summary = $('detail-summary');
  summary.replaceChildren();
  addSummaryRow(summary, 'Status', statusBadge(run));
  addSummaryRow(summary, 'Goal', run.goal, 'pre');
  addSummaryRow(summary, 'Working dir', run.workingDir, 'mono');
  addSummaryRow(summary, 'Mode', run.mode);
  addSummaryRow(summary, 'Started', formatTime(run.createdAt));
  if (run.outcome) {
    addSummaryRow(summary, 'Result', run.outcome.result);
    addSummaryRow(summary, 'Critic verdict', run.outcome.criticVerdict);
    addSummaryRow(summary, 'Critic notes', run.outcome.criticNotes, 'pre');
  }
  addSummaryRow(summary, 'Error', run.error, 'pre');

  $('cancel-button').hidden = !ACTIVE.has(run.status);

  const hasQuestion = run.status === 'running' && Boolean(run.pendingQuestion);
  $('question-panel').hidden = !hasQuestion;
  $('question-text').textContent = hasQuestion ? run.pendingQuestion : '';

  renderSteps(Array.isArray(ledger) ? ledger : []);
}

function renderSteps(entries) {
  $('no-steps').hidden = entries.length > 0;
  $('steps').replaceChildren(...entries.map((entry) => {
    const action = entry.chosenAction || {};
    const input = action.input && typeof action.input === 'object' ? action.input : {};
    const row = el('tr');
    row.append(
      el('td', entry.stepNumber),
      el('td', action.kind || ''),
      el('td', typeof input.path === 'string' ? input.path : '', 'mono'),
      el('td', entry.actualResult ? entry.actualResult.status : ''),
      el('td', entry.verificationResult ? entry.verificationResult.status : ''),
    );
    return row;
  }));
}

function stopDetailPolling() {
  if (detailTimer) clearTimeout(detailTimer);
  detailTimer = null;
  detailGeneration += 1;
}

async function pollDetail(runId, generation) {
  try {
    const id = encodeURIComponent(runId);
    const [run, ledger] = await Promise.all([api(`/api/runs/${id}`), api(`/api/runs/${id}/ledger`)]);
    if (generation !== detailGeneration) return;
    showError($('detail-error'), '');
    renderDetail(run, ledger);
    if (!ACTIVE.has(run.status)) return;
  } catch (err) {
    if (generation !== detailGeneration) return;
    showError($('detail-error'), `Could not load run: ${err.message}`);
  }
  detailTimer = setTimeout(() => pollDetail(runId, generation), DETAIL_POLL_MS);
}

function selectRun(runId) {
  stopDetailPolling();
  selectedRunId = runId;
  $('detail').hidden = !runId;
  showError($('answer-error'), '');
  $('answer').value = '';
  if (runId) pollDetail(runId, detailGeneration);
  refreshList();
}

function runIdFromHash() {
  const match = /^#\/runs\/(.+)$/.exec(location.hash);
  return match ? decodeURIComponent(match[1]) : null;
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
    const accepted = await api('/api/runs', { method: 'POST', body: JSON.stringify(request) });
    showError($('start-error'), '');
    rememberDir(workingDir);
    $('goal').value = '';
    location.hash = `#/runs/${encodeURIComponent(accepted.runId)}`;
  } catch (err) {
    showError($('start-error'), `Could not start run: ${err.message}`);
  } finally {
    $('start-button').disabled = false;
  }
}

async function onCancel() {
  if (!selectedRunId || !confirm('Cancel this run?')) return;
  $('cancel-button').disabled = true;
  try {
    await api(`/api/runs/${encodeURIComponent(selectedRunId)}/cancel`, { method: 'POST' });
    showError($('detail-error'), '');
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
  } catch (err) {
    showError($('answer-error'), `Could not send answer: ${err.message}`);
  } finally {
    $('answer-button').disabled = false;
  }
}

$('start-form').addEventListener('submit', onStart);
$('answer-form').addEventListener('submit', onAnswer);
$('cancel-button').addEventListener('click', onCancel);
window.addEventListener('hashchange', () => selectRun(runIdFromHash()));

renderRecentDirs();
selectRun(runIdFromHash());
setInterval(refreshList, LIST_POLL_MS);
