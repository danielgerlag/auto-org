import { esc, btn } from './components.js';
import { icon, vendors } from './icons.js';
import { sidebar, bar, pageName, pageView, events, form, evidence } from './views.js';
import { callList, callDetail } from './vendors.js';

const $ = selector => document.querySelector(selector);
const panel = $('#panel');
const page = () => pageName(location.hash.slice(1)) ? location.hash.slice(1) : 'walkthroughs';
let state, toastTimer, fetching, dirty, busy = false;
let inspector, selection = 0;
let flow, traffic;

async function api(path, body) {
  const response = await fetch('/api/' + path, body ? {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body),
  } : {});
  if (!response.ok) throw new Error((await response.json()).error || `HTTP ${response.status}`);
  return path === 'export' ? response.blob() : response.json();
}

function toast(text, error = false) {
  clearTimeout(toastTimer);
  $('#toast').textContent = '';
  const target = panel.open ? $('#panel-message') : $('#toast');
  target.textContent = text;
  target.className = error ? 'error' : '';
  toastTimer = setTimeout(() => { target.textContent = ''; }, error ? 9000 : 3200);
}

function render() {
  if (!state) return;
  const id = page();
  const focused = document.activeElement;
  const intent = focused.dataset.do;
  const query = $('#audit-query')?.value;
  const position = focused.id === 'audit-query' ? focused.selectionStart : null;
  const navScroll = $('#sidebar nav')?.scrollTop;
  const expandedRun = $('.guide-details[open]')?.dataset.run;
  document.title = `${pageName(id)} | PulseMetrics`;
  document.body.classList.toggle('presenting', id === 'present');
  $('#connection').textContent = state.problem;
  $('#sidebar').innerHTML = sidebar(state, id);
  if (navScroll) $('#sidebar nav').scrollTop = navScroll;
  $('#bar').innerHTML = bar(state, id);
  $('#view').innerHTML = pageView(state, id);
  flow?.update(state, traffic);
  const details = $('.guide-details');
  if (details && details.dataset.run === expandedRun) details.open = true;
  if (query && $('#audit-query')) {
    $('#audit-query').value = query;
    filterAudit(query);
  }
  if (!panel.open && !focused.isConnected) {
    const replacement = intent ? $(`[data-do="${CSS.escape(intent)}"]`) : focused.id && document.getElementById(focused.id);
    if (replacement) {
      replacement.focus({preventScroll: true});
      if (position !== null) replacement.setSelectionRange(position, position);
    }
  }
}

function refresh() {
  dirty = true;
  if (!fetching) fetching = (async () => {
    try {
      while (dirty) {
        dirty = false;
        state = await api('state');
        render();
        if (panel.open && inspector && !inspector.before && !inspector.id) await showCalls(inspector.vendor, 0, true);
      }
    } catch (e) {
      $('#connection').textContent = `Cannot refresh company: ${e.message}`;
    } finally {
      fetching = null;
    }
  })();
  return fetching;
}

function show(title, content, wide = false, back = '') {
  panel.className = wide ? 'wide' : '';
  panel.innerHTML = `<div class="panel-top">${back ? btn(back, 'Back', 'back', 'quiet') : ''}
    <h2 id="panel-title">${esc(title)}</h2>
    <button class="icon-btn" data-do="close" aria-label="Close panel">${icon('close')}</button></div>
    <div id="panel-message" role="alert"></div><div class="panel-body">${content}</div>`;
  if (!panel.open) panel.showModal();
  panel.scrollTop = 0;
  panel.querySelector('[data-do="close"]').focus({preventScroll: true});
}

async function showCalls(vendor = '', before = 0, update = false) {
  const seq = ++selection;
  const rows = await api(`calls?vendor=${encodeURIComponent(vendor)}&before=${before}`);
  if (seq !== selection) return;
  inspector = {vendor, before};
  const html = callList(state, rows, vendor, before);
  if (update) {
    panel.querySelector('.panel-body').innerHTML = html;
  } else {
    show('Vendor API inspector', html, true);
  }
}

async function detail(id) {
  const seq = ++selection;
  const call = await api(`calls/${id}`);
  if (seq !== selection) return;
  inspector = {...inspector, id};
  show(`${vendors[call.vendor][0]} / ${call.op}`, callDetail(state, call), true,
    `calls:${inspector.vendor || ''}:${inspector.before || 0}`);
}

async function commit(data) {
  if (busy) return;
  busy = true;
  document.body.classList.add('busy');
  try {
    const reply = await api('act', {...data, run: state.run});
    panel.close();
    if (data.action === 'new') location.hash = 'overview';
    if (data.action === 'walkthrough' || data.action === 'leave') {
      location.hash = 'walkthroughs';
      window.scrollTo(0, 0);
    }
    if (data.action === 'leave') toast(`Back in your company / run ${reply.run}`);
    if (!state.guide && reply.ticket) toast(`Sent to AutoOrg / ${reply.ticket}`);
    if (!state.guide && reply.resolved) toast(data.approved ? 'Approval recorded' : 'Request declined');
    if (data.action === 'settings') toast('Market conditions updated');
    await refresh();
  } finally {
    busy = false;
    document.body.classList.remove('busy');
  }
}

async function download(large) {
  const blob = await api('export', {large, run: state.run});
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = large ? 'pulse-events.csv' : 'pulse-traffic.csv';
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1500);
  if (!state.guide) toast(large ? '10,001 sample events exported' : 'Traffic report exported');
}

async function handle(name) {
  const [action, param, cursor] = name.split(':');
  switch (action) {
    case 'menu': return document.body.classList.toggle('menu-open');
    case 'close': return panel.close();
    case 'map': return $('#live-flow').scrollIntoView({block: 'start'});
    case 'walkthrough': return commit({action, role: param});
    case 'leave': return commit({action});
    case 'proof': return show('Company laws / finite model', evidence(state), true);
    case 'events': return show('Inject an event', events(state), true);
    case 'new':
    case 'settings':
    case 'request': return show({new: 'Start a new run', settings: 'Market conditions', request: 'Request a feature'}[action], form(state, action));
    case 'calls': return showCalls(param, Number(cursor) || 0);
    case 'detail': return detail(param);
    case 'export':
    case 'large': return download(action === 'large');
    case 'approve':
    case 'reject': return commit({action: 'decision', taskId: param, approved: action === 'approve'});
    case 'speed':
    case 'refund': return commit({action, [action === 'refund' ? 'amount' : 'speed']: Number(param)});
    case 'retry': return commit({action, id: param});
    default: return commit({action, target: param});
  }
}

function filterAudit(query) {
  document.querySelectorAll('#audit-results tbody tr').forEach(row => {
    row.hidden = !row.textContent.toLowerCase().includes(query.toLowerCase());
  });
}

document.addEventListener('click', e => {
  const button = e.target.closest('[data-do]');
  if (button) {
    if (button.dataset.do !== 'menu') document.body.classList.remove('menu-open');
    handle(button.dataset.do).catch(error => toast(error.message, true));
  }
  if (e.target.closest('a')) document.body.classList.remove('menu-open');
});
panel.addEventListener('close', () => { inspector = null; selection++; });
panel.addEventListener('click', e => {
  if (e.target === panel && e.clientX < panel.getBoundingClientRect().left) panel.close();
});
document.addEventListener('change', e => {
  if (e.target.id === 'speed') handle('speed:' + e.target.value).catch(error => toast(error.message, true));
  if (e.target.name === 'scenario') panel.querySelector('[name="cash"]').value = e.target.dataset.capital;
});
document.addEventListener('input', e => {
  if (e.target.type === 'range') e.target.nextElementSibling.value = e.target.value;
  if (e.target.id === 'audit-query') filterAudit(e.target.value);
});
panel.addEventListener('submit', e => {
  e.preventDefault();
  const values = Object.fromEntries(new FormData(e.target));
  const action = e.target.dataset.kind;
  const data = action === 'request' ? {action: 'feature', ...values} :
    action === 'new' ? {action, ...values, seed: Number(values.seed), cash: Number(values.cash)} :
      {action, values: Object.fromEntries(Object.entries(values).map(([k, v]) => [k, Number(v)]))};
  commit(data).catch(error => toast(error.message, true));
});
window.addEventListener('hashchange', () => {
  panel.close();
  render();
  window.scrollTo(0, 0);
});
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') {
    document.body.classList.remove('menu-open');
    if (!panel.open && page() === 'present') location.hash = 'overview';
  }
});
const stream = new EventSource('/events');
stream.onmessage = refresh;
stream.addEventListener('flow', async event => {
  try {
    traffic = JSON.parse(event.data);
    flow ??= await import('./flow.js');
    if (state) flow.update(state, traffic);
  } catch (error) {
    $('#connection').textContent = `Cannot update the company map: ${error.message}`;
  }
});
stream.onerror = () => {
  $('#connection').textContent = 'Vendor services disconnected. Reconnecting...';
  if (flow && state) {
    traffic = {...traffic, connected: false};
    flow.update(state, traffic);
  }
};
window.addEventListener('pageshow', refresh);
