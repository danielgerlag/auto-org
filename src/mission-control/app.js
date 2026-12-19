import { connect } from './api.js';
import { eventBatch, mapEventKey, subscribe } from './stream.js';
import { inboxEventKey } from './inbox.js';

const $ = selector => document.querySelector(selector);
function element(tag, text) {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
}

const pages = new Map([
  ['overview', ['Overview', 'Command', 'operations', 'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z']],
  ['orgs', ['Organizations', 'Command', 'operations', 'M4 21V3h11v18m0-12h5v12M2 21h20M8 7h3m-3 4h3m-3 4h3']],
  ['cluster', ['Cluster', 'Command', 'operations', 'M9 2h6v6H9zM2 16h6v6H2zM16 16h6v6h-6zM12 8v4m-7 4v-4h14v4']],
  ['deploy', ['Deploy', 'Command', 'operations', 'M12 16V3m-6 6 6-6 6 6M4 15v6h16v-6']],
  ['map', ['Map', 'Explore', 'explore', 'M3 6 9 3l6 3 6-3v15l-6 3-6-3-6 3zM9 3v15m6-12v15']],
  ['state', ['State', 'Explore', 'explore', 'M3 6a9 3 0 1 0 18 0 9 3 0 1 0-18 0v12a9 3 0 0 0 18 0V6M3 12a9 3 0 0 0 18 0']],
  ['inbox', ['Inbox', 'Explore', 'explore', 'M2 14 6 4h12l4 10v6H2zM2 14h6l2 3h4l2-3h6']],
  ['sandboxes', ['Sandboxes', 'Explore', 'sandboxes', 'M4 5h16a1 1 0 0 1 1 1v12a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1zm3 5 3 2.5L7 15m5 0h5']],
  ['flights', ['Flights', 'Evidence', 'evidence', 'M2 12h5l3-9 4 18 3-9h5']],
  ['intelligence', ['Intelligence', 'Evidence', 'evidence', 'M3 20h18M5 16v-5m7 5V4m7 12V8']],
  ['assurance', ['Assurance', 'Evidence', 'evidence', 'M12 2 3 6v5q0 7 9 11 9-4 9-11V6zM8 12l3 3 5-6']],
  ['whatif', ['What if', 'Evidence', 'counterfactual', 'M6 3v6m0 0a3 3 0 1 0 0 6 3 3 0 1 0 0-6zm0 6v12M18 3a3 3 0 1 0 0 6 3 3 0 1 0 0-6zm0 6q0 6-9 6']],
  ['fleet', ['Fleet', 'Manage', 'fleet', 'M2 7 12 2l10 5-10 5zM2 12l10 5 10-5M2 17l10 5 10-5']],
]);
const icons = {
  close: 'M6 6l12 12M6 18 18 6',
  menu: 'M3 5h18M3 12h18M3 19h18',
  server: 'M3 3h18v7H3zM3 14h18v7H3zM7 6.5h1m-1 11h1',
  refresh: 'M21 10a9 9 0 1 0-1 7M21 4v6h-6',
  search: 'M18 10.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 1 1 15 0zM16 16l5 5',
  light: 'M17 12a5 5 0 1 0-10 0 5 5 0 1 0 10 0zM12 2v2m0 16v2M2 12h2m16 0h2M5 5l1 1m12 12 1 1M5 19l1-1M18 6l1-1',
  dark: 'M21 14A9 9 0 0 1 10 3a9 9 0 1 0 11 11Z',
};
function icon(path) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  svg.classList.add('glyph');
  const line = document.createElementNS(svg.namespaceURI, 'path');
  line.setAttribute('d', path);
  svg.append(line);
  return svg;
}
for (const node of document.querySelectorAll('[data-icon]')) node.prepend(icon(icons[node.dataset.icon]));

const theme = $('#theme');
function setTheme(value) {
  document.documentElement.dataset.theme = value;
  const next = value === 'light' ? 'dark' : 'light';
  theme.replaceChildren(icon(icons[next]));
  theme.title = `Switch to ${next} theme`;
  theme.setAttribute('aria-label', theme.title);
  theme.onclick = () => {
    setTheme(next);
    try { localStorage.setItem('mission-theme', next); } catch {}
  };
}
let preference;
try { preference = localStorage.getItem('mission-theme'); } catch {}
setTheme(preference === 'light' ? 'light' : 'dark');

const rail = $('#rail');
const mobile = matchMedia('(max-width: 820px)');
function menu(open) {
  rail.classList.toggle('expanded', open);
  rail.inert = mobile.matches && !open;
  $('#workspace').inert = open;
  $('#shade').hidden = !open;
  $('#menu').setAttribute('aria-expanded', String(open));
  if (open) $('#close-menu').focus();
}
function closeMenu() {
  menu(false);
  $('#menu').focus();
}
menu(false);
mobile.onchange = () => menu(false);
$('#menu').onclick = () => menu(true);
$('#close-menu').onclick = $('#shade').onclick = closeMenu;
$('.skip').onclick = event => {
  event.preventDefault();
  $('#content').focus();
};

function hash(page, orgId, params = {}) {
  const query = new URLSearchParams(params);
  if (orgId != null) query.set('org', orgId);
  return `#${page}${query.size ? '?' + query : ''}`;
}
function routeParts(route) {
  const [name, query] = route.replace(/^#\/?/, '').split(/\?(.*)/s);
  return { page: pages.has(name) ? name : null, params: new URLSearchParams(query) };
}
function go(page, orgId, params) {
  const target = hash(page, orgId, params);
  if (location.hash === target) return refresh();
  location.hash = target;
}

let current, selected, orgs = [], capabilities = [];
const nav = $('nav');
const picker = $('#org');
let group;
for (const [page, [title, section, , path]] of pages) {
  if (section !== group) nav.append(element('small', group = section));
  const link = element('a', title);
  link.prepend(icon(path));
  link.dataset.page = page;
  nav.append(link);
}
nav.onclick = event => {
  if (event.target.closest('a') && mobile.matches) closeMenu();
};
picker.onchange = () => go(current, picker.value);
function updateLinks() {
  for (const link of nav.querySelectorAll('a')) {
    link.href = hash(link.dataset.page, selected);
    if (link.dataset.page === current) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
  }
}

const palette = $('#palette');
const query = $('#query');
const results = $('#results');
let active;
function highlight(index) {
  if (!results.children.length) return;
  results.children[active]?.setAttribute('aria-selected', 'false');
  active = (index + results.children.length) % results.children.length;
  const item = results.children[active];
  item.setAttribute('aria-selected', 'true');
  query.setAttribute('aria-activedescendant', item.id);
  item.scrollIntoView({ block: 'nearest' });
}
function search() {
  const term = query.value.trim().toLowerCase();
  results.replaceChildren();
  query.removeAttribute('aria-activedescendant');
  function option(title, subtitle, path, action) {
    if (!`${title} ${subtitle}`.toLowerCase().includes(term)) return;
    const item = element('div', title);
    const index = results.children.length;
    item.id = `result-${index}`;
    item.setAttribute('role', 'option');
    item.prepend(icon(path));
    item.append(element('small', subtitle));
    item.onclick = () => {
      palette.close();
      action();
    };
    results.append(item);
  }
  for (const [page, [title, section, , path]] of pages) {
    if (page !== 'whatif' || capabilities.includes('counterfactual'))
      option(title, section, path, () => go(page, selected));
  }
  for (const org of orgs) {
    const fingerprint = [org.lawSha256, org.contractSha256].find(value => term && value?.toLowerCase().includes(term));
    option(org.name || org.id, fingerprint || [org.id, org.version].filter(Boolean).join(' · '),
      pages.get('orgs')[3], () => go('orgs', org.id));
  }
  if (term && selected) {
    const value = query.value.trim();
    if (capabilities.includes('flights'))
      option(value, 'Find correlation ID', pages.get('flights')[3], () => go('flights', selected, { correlation: value }));
    if (capabilities.includes('state'))
      option(value, 'Search actor state', pages.get('state')[3], () => go('state', selected, { key: value }));
    if (capabilities.includes('sandboxes'))
      option(value, 'Search agent sandboxes', pages.get('sandboxes')[3], () => go('sandboxes', selected, { q: value }));
    if (capabilities.includes('counterfactual'))
      option(value, 'What if… replay this correlation under a changed law', pages.get('whatif')[3], () => go('whatif', selected, { correlation: value }));
  }
  if (results.children.length) highlight(0);
  else results.textContent = 'No matching pages or organizations';
}
function openSearch() {
  if ($('#search').hidden) return;
  if (rail.classList.contains('expanded')) closeMenu();
  palette.showModal();
  query.value = '';
  query.focus();
  search();
}
if (/Mac|iPhone|iPad/.test(navigator.platform)) $('#search kbd').textContent = '⌘ K';
$('#search').onclick = openSearch;
$('.query button').onclick = () => palette.close();
query.oninput = search;
query.onkeydown = event => {
  if (event.isComposing) return;
  if (event.key === 'Enter') results.children[active]?.click();
  if (['ArrowDown', 'ArrowUp'].includes(event.key)) {
    event.preventDefault();
    highlight(active + (event.key === 'ArrowDown' ? 1 : -1));
  }
};
document.addEventListener('keydown', event => {
  if (event.defaultPrevented || event.isComposing || document.querySelector('dialog[open]')) return;
  if (event.key === 'Escape' && rail.classList.contains('expanded')) closeMenu();
  const editing = event.target.isContentEditable || event.target.matches('input,textarea,select');
  if (((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === 'k') || (event.key === '/' && !editing)) {
    event.preventDefault();
    openSearch();
  }
});

let toastTimer;
function notify(message) {
  clearTimeout(toastTimer);
  $('#toast').textContent = message;
  toastTimer = setTimeout(() => { $('#toast').textContent = ''; }, 4500);
}

const view = $('#view');
const decision = $('#decision');
async function confirmAction({ title, detail, action, context, danger = false, payload }, signal) {
  if (decision.open || signal?.aborted) return false;
  decision.dataset.danger = danger;
  decision.querySelector('strong').textContent = context;
  $('#decision-title').textContent = title;
  $('#decision-detail').textContent = detail;
  const preview = decision.querySelector('pre');
  preview.hidden = payload === undefined;
  preview.textContent = JSON.stringify(payload, null, 2);
  decision.querySelector('[value=apply]').textContent = action;
  decision.returnValue = '';
  const cancel = () => decision.close('back');
  signal?.addEventListener('abort', cancel, { once: true });
  decision.showModal();
  await new Promise(resolve => decision.addEventListener('close', resolve, { once: true }));
  signal?.removeEventListener('abort', cancel);
  return !signal?.aborted && decision.returnValue === 'apply';
}
const failure = $('#failure');
const status = $('#status');
let mounted, pending, timer, dirty, lastSuccess;
let unsubscribe, connected = false, enqueue, missed, needsReload, needsSnapshot;
const scrolled = new Set();
view.addEventListener('scroll', event => {
  if (event.target.scrollTop || event.target.scrollLeft) scrolled.add(event.target);
  else scrolled.delete(event.target);
}, true);
function mount(root) {
  const positions = [];
  for (const node of scrolled) {
    if (!view.contains(node)) continue;
    const path = [];
    for (let child = node; child !== view; child = child.parentNode)
      path.unshift(Array.prototype.indexOf.call(child.parentNode.children, child));
    positions.push({ path, left: node.scrollLeft, top: node.scrollTop });
  }
  scrolled.clear();
  view.replaceChildren(root);
  for (const { path, left, top } of positions) {
    const node = path.reduce((parent, index) => parent?.children[index], view);
    node?.scrollTo?.(left, top);
  }
}
let editRevision = 0;
function edited() {
  dirty = true;
  editRevision++;
}
view.addEventListener('input', edited);
view.addEventListener('change', edited);
view.addEventListener('deployment-applied', () => { dirty = false; });
function paused() {
  return dirty || document.hidden || document.querySelector('dialog[open],details[open],[data-playing="true"]') ||
    view.contains(document.activeElement) || picker === document.activeElement || !getSelection().isCollapsed;
}
function indicate(label) {
  status.textContent = label;
  status.dataset.state = label;
  status.title = lastSuccess ? `Last updated ${lastSuccess.toLocaleTimeString()}` : label;
}
function statusLabel() {
  return connected && current !== 'fleet' ? 'Live' : 'Polling';
}
function receive(frame) {
  if (pending || document.hidden) missed = true;
  else enqueue?.(frame);
}
function connectStream() {
  if (!window.EventSource || unsubscribe) return;
  unsubscribe = subscribe(receive, online => {
    connected = online;
    if (online) receive({ eventType: 'resync' });
    else if (mounted && failure.hidden && !needsReload) indicate('Polling');
  });
}
function watch(api, update, signal) {
  const page = current;
  const scope = selected;
  let sampled = Date.now();
  const batch = eventBatch(signal, async frames => {
    if (pending || document.hidden) {
      missed = true;
      return;
    }
    const full = needsSnapshot || frames.some(e => e.eventType === 'resync');
    needsSnapshot = false;
    const deployment = frames.some(e => e.eventType === 'deployment');
    if (full || deployment) {
      const inventory = await api.orgs(signal);
      signal.throwIfAborted();
      if ((deployment && !api.has('orgs')) || JSON.stringify(inventory) !== JSON.stringify(orgs)) needsReload = true;
    }
    if (pending) {
      missed = true;
      return;
    }
    if (!needsReload && typeof update === 'function') {
      const events = full ? [{ eventType: 'resync' }] : frames;
      const handled = await update(events);
      signal.throwIfAborted();
      if (!handled) needsReload = true;
    }
    if (needsReload) {
      if (!paused()) return load(true);
      indicate('Stale');
      status.title = 'Deployment changed. Refresh to load the current version.';
      return;
    }
    if (full) {
      sampled = Date.now();
      failure.hidden = true;
    }
    lastSuccess = new Date();
    indicate(statusLabel());
  }, error => {
    needsSnapshot = true;
    failure.querySelector('span').textContent = `Live update failed. ${error.message}`;
    failure.hidden = false;
    indicate('Stale');
  }, page === 'inbox' ? { delay: 350, key: frame => inboxEventKey(frame, scope, api) }
    : page === 'map' ? { key: mapEventKey } : {});
  enqueue = frame => {
    if (page === 'fleet') return;
    if (frame.eventType === 'deployment' || frame.eventType === 'resync' || frame.eventType === 'sample')
      return batch(frame);
    if (typeof update !== 'function' || needsReload || needsSnapshot) return;
    if (api.has('orgs') && frame.orgId !== scope && page !== 'overview' && page !== 'inbox') return;
    if (page === 'state' && frame.eventType !== 'actor_state') return;
    if (page === 'sandboxes' && frame.eventType !== 'sandbox_event') return;
    if (['flights', 'intelligence', 'assurance'].includes(page) && frame.eventType !== 'flight') return;
    if (page === 'map' && !frame.eventType.startsWith('role_task_') &&
        !['flight', 'packet', 'node_status', 'actor_state', 'telemetry_tick'].includes(frame.eventType)) return;
    batch(frame);
  };
  timer = setInterval(() => {
    if (pending || document.hidden) return;
    if (page === 'fleet' || needsReload || (!connected && typeof update !== 'function')) {
      if (!paused()) load(true);
      else indicate(needsReload ? 'Stale' : 'Paused');
    } else if (!connected || needsSnapshot || Date.now() - sampled >= 60000) {
      // Some changes (e.g. another replica's writes) are not local engine signals.
      batch({ eventType: 'resync' });
    } else if (page === 'overview' || page === 'cluster') batch({ eventType: 'sample' });
  }, 10000);
  signal.addEventListener('abort', () => clearInterval(timer), { once: true });
}
function refresh() {
  return load(false);
}
async function load(background) {
  if (!mounted) clearTimeout(timer);
  pending?.abort();
  missed = false;
  const request = pending = new AbortController();
  const { signal } = request;
  const route = location.hash;
  let page = current;
  const revision = editRevision;
  const { page: requestedPage, params } = routeParts(route);
  const id = params.get('org') ?? selected;
  const root = element('div', '');
  root.className = 'stack';
  $('#refresh').classList.add('busy');
  if (!background) indicate('Syncing');
  const timeout = setTimeout(() => request.abort('timeout'), 30000);
  try {
    const api = await connect(signal);
    signal.throwIfAborted();
    if (api.has('stream')) connectStream();
    const gateway = api.has('fleet');
    if (gateway) {
      $('.scope').hidden = true;
      $('#search').hidden = true;
      for (const child of nav.children) child.hidden = child.dataset.page !== 'fleet';
      if (page !== 'fleet') {
        location.replace('#fleet');
        return;
      }
    }
    const list = page === 'fleet' ? orgs : await api.orgs(signal);
    signal.throwIfAborted();
    if (!requestedPage && page === 'map' && !((api.has('topology') || api.has('bootstrap')) && list.length > 0)) {
      page = current = 'overview';
      const [title, section] = pages.get(current);
      document.title = `${title} · Mission Control · AutoOrg`;
      $('#section').textContent = section;
      $('h1').textContent = title;
    }
    const org = list.find(item => item.id === id) ?? (id == null ? list[0] : null) ?? null;
    const module = await import(`./${pages.get(page)[2]}.js`);
    signal.throwIfAborted();
    const update = await module.render({ root, api, orgs: page === 'fleet' ? undefined : list, org, page, params, signal, go, refresh, notify,
      confirmAction: options => confirmAction(options, signal) });
    signal.throwIfAborted();
    if (route !== location.hash) return;
    if (revision !== editRevision || (background && paused())) {
      indicate(failure.hidden ? 'Paused' : 'Stale');
      return;
    }

    mounted?.abort();
    mounted = request;
    capabilities = api.info.capabilities;
    // Hosts without counterfactual replay (Python visualizer, control planes) hide the page; a direct link explains why.
    const whatIf = nav.querySelector('a[data-page="whatif"]');
    if (whatIf && !gateway) whatIf.hidden = !(api.has('counterfactual') && api.info.mode !== 'control') && current !== 'whatif';
    orgs = list;
    selected = org?.id ?? id;
    picker.replaceChildren(...list.map(item => new Option(item.name || item.id, item.id)));
    if (!org) picker.prepend(new Option(id == null ? 'No organizations' : 'Unavailable', ''));
    picker.value = org?.id ?? '';
    picker.disabled = !list.length;
    updateLinks();
    $('#runtime').textContent = api.info.runtime;
    $('#cluster').textContent = [api.info.cluster, api.info.mode].filter(Boolean).join(' · ');
    mount(root);
    needsReload = needsSnapshot = false;
    watch(api, update, signal);
    dirty = false;
    lastSuccess = new Date();
    failure.hidden = true;
    indicate(statusLabel());
  } catch (error) {
    if (pending !== request || location.hash !== route) return;
    const message = signal.reason === 'timeout' ? 'Request timed out' : error.message || String(error);
    if (!mounted) view.replaceChildren();
    else needsReload = true;
    failure.querySelector('span').textContent = mounted ? `Showing earlier data. ${message}` : message;
    failure.hidden = false;
    indicate(mounted ? 'Stale' : 'Offline');
  } finally {
    clearTimeout(timeout);
    if (mounted !== request) request.abort();
    if (pending === request) {
      pending = null;
      $('#refresh').classList.remove('busy');
      if (!mounted) timer = setTimeout(refresh, 10000);
      else if (missed) enqueue({ eventType: 'resync' });
    }
  }
}
let activeHash;
async function navigate() {
  if (current === 'deploy' && dirty) {
    const target = location.hash;
    if (decision.open) {
      const closed = new Promise(resolve => decision.addEventListener('close', resolve, { once: true }));
      decision.close('back');
      await closed;
      if (target !== location.hash) return;
    }
    const discard = await confirmAction({ context: 'Deployment', title: 'Discard your draft?',
      detail: 'Leaving this page will remove the candidate and any bindings you entered.', action: 'Discard draft', danger: true });
    if (target !== location.hash) return;
    if (!discard) {
      history.replaceState(null, '', activeHash);
      picker.value = selected ?? '';
      return;
    }
  }
  activeHash = location.hash;
  const { page, params } = routeParts(location.hash);
  current = page ?? 'map';
  selected = params.get('org') ?? undefined;
  picker.replaceChildren(new Option(selected || 'Loading…', ''));
  picker.disabled = true;
  const [title, section] = pages.get(current);
  document.title = `${title} · Mission Control · AutoOrg`;
  $('#section').textContent = section;
  $('h1').textContent = title;
  updateLinks();
  mounted?.abort();
  mounted = lastSuccess = null;
  scrolled.clear();
  dirty = false;
  failure.hidden = true;
  const loading = element('div', `Loading ${title.toLowerCase()}…`);
  loading.className = 'empty';
  view.replaceChildren(loading);
  if (palette.open) palette.close();
  menu(false);
  window.scrollTo(0, 0);
  $('#content').focus({ preventScroll: true });
  refresh();
}
$('#refresh').onclick = $('#failure button').onclick = async () => {
  if (!dirty || await confirmAction({ context: pages.get(current)[0], title: 'Reload this view?',
    detail: 'Your unsaved changes will be discarded.', action: 'Discard and reload', danger: true }, mounted?.signal)) refresh();
};
window.addEventListener('hashchange', navigate);
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) receive({ eventType: 'resync' });
});
window.addEventListener('pagehide', () => {
  unsubscribe?.();
  unsubscribe = null;
  connected = false;
});
window.addEventListener('pageshow', event => {
  if (event.persisted && capabilities.includes('stream')) connectStream();
});
window.addEventListener('beforeunload', event => {
  if (current === 'deploy' && dirty) event.preventDefault();
});
window.addEventListener('online', () => {
  if (!mounted && !pending) refresh();
  else receive({ eventType: 'resync' });
});
navigate();
