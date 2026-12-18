import { button, el, metric } from './ui.js';

function stateBadge(state) {
  const s = (state || 'unknown').toLowerCase();
  const cls = s === 'running' ? 'badge sbx-running'
    : s === 'snapshotted' ? 'badge sbx-snapshotted'
    : s === 'terminated' ? 'badge danger'
    : 'badge muted';
  return el('span', cls, state || 'unknown');
}

function formatTime(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

function formatBytes(n) {
  if (!Number.isFinite(n) || n < 0) return '—';
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KiB`;
  return `${(n / (1024 * 1024)).toFixed(1)} MiB`;
}

export async function render({ root, api, org, params, signal, notify, confirmAction }) {
  if (!org) {
    root.append(el('section', 'card', el('p', 'muted', 'Select an organization to inspect agent sandboxes.')));
    return;
  }

  if (!api.has('sandboxes')) {
    root.append(el('section', 'card',
      el('h2', '', 'Portable Agent Sandboxes'),
      el('p', 'muted', 'Sandboxes are not enabled on this organization. Configure a [sandboxes] section and [agents.<Name>].sandbox_profile in bindings/aorg.<env>.toml to attach isolated workspaces to agents.')));
    return;
  }

  let selectedAgent = params.get('agent') || null;
  let selectedThread = params.get('thread') || null;
  let activeTab = params.get('tab') || 'files';
  let currentPath = '.';
  let filterQuery = params.get('q') || '';
  let filterState = params.get('state') || '';
  let livePaused = false;
  let lastInventorySig = '';
  let currentDetail = null;
  let inspectorRefs = null;
  let refreshTimer = null;
  let refreshInFlight = false;
  let refreshQueued = false;

  signal?.addEventListener('abort', () => {
    if (refreshTimer) clearTimeout(refreshTimer);
  }, { once: true });

  const summaryRow = el('div', 'sbx-metrics');
  const filterBar = el('div', 'row sbx-filters');
  const searchInput = el('input', '');
  searchInput.type = 'search';
  searchInput.placeholder = 'Filter by agent, thread key, sandbox ID, or profile…';
  searchInput.value = filterQuery;
  const stateSelect = el('select', '');
  for (const [val, label] of [['', 'All states'], ['running', 'Running'], ['snapshotted', 'Snapshotted'], ['terminated', 'Terminated']]) {
    const opt = el('option', '', label);
    opt.value = val;
    if (val === filterState) opt.selected = true;
    stateSelect.append(opt);
  }
  const liveToggleBtn = button('Live: On', () => {
    livePaused = !livePaused;
    liveToggleBtn.textContent = livePaused ? 'Live: Paused' : 'Live: On';
    liveToggleBtn.className = livePaused ? '' : 'primary';
    if (!livePaused) scheduleBackgroundRefresh(true);
  }, 'primary');
  const manualRefreshBtn = button('Refresh', () => {
    void refreshNow(false);
  });
  filterBar.append(searchInput, stateSelect, liveToggleBtn, manualRefreshBtn);

  const tableHost = el('div', 'sbx-table-host');
  const inspectorHost = el('div', 'sbx-inspector');
  const listCard = el('section', 'card stack',
    el('div', 'row sbx-head', el('h2', '', 'Active & Persisted Sandboxes'), el('small', 'muted', '')),
    filterBar,
    tableHost);
  root.append(summaryRow, listCard, inspectorHost);

  function selectedKey() {
    return selectedAgent && selectedThread ? `${selectedAgent}::${selectedThread}` : null;
  }

  async function loadInspector({ background = false } = {}) {
    const key = selectedKey();
    if (!key) {
      currentDetail = null;
      inspectorRefs = null;
      inspectorHost.replaceChildren();
      return;
    }
    const switching = !inspectorRefs || inspectorRefs.key !== key;
    if (!background && switching) {
      inspectorRefs = null;
      inspectorHost.replaceChildren(el('section', 'card', el('p', 'muted', `Loading sandbox ${selectedAgent} / ${selectedThread}…`)));
    }
    try {
      const detail = await api.getSandbox(org.id, selectedAgent, selectedThread, signal);
      signal?.throwIfAborted();
      if (selectedKey() !== key) return;
      currentDetail = detail;
      if (background && inspectorRefs && inspectorRefs.key === key) {
        patchInspectorInPlace(detail);
      } else {
        renderInspector(detail);
      }
    } catch (err) {
      if (err?.name === 'AbortError' || signal?.aborted) return;
      if (!background) {
        inspectorRefs = null;
        inspectorHost.replaceChildren(el('section', 'card', el('p', 'danger', `Failed to inspect sandbox: ${err.message}`)));
      }
    }
  }

  function eventsSignature(events) {
    if (!events?.length) return '0';
    const last = events[events.length - 1];
    return `${events.length}:${last?.timestampUtc || ''}:${last?.kind || ''}:${last?.summary || ''}`;
  }

  function patchInspectorInPlace(detail) {
    if (!inspectorRefs) return;
    const { lease, recentEvents = [] } = detail;
    const metaText = `${lease.sandboxId} · backend=${lease.backend} · host=${lease.hostNode} · migrations=${lease.migrationCount ?? 0}`;
    if (inspectorRefs.metaEl.textContent !== metaText) inspectorRefs.metaEl.textContent = metaText;
    if (inspectorRefs.lastState !== lease.state) {
      const nextBadge = stateBadge(lease.state);
      inspectorRefs.badgeEl.replaceWith(nextBadge);
      inspectorRefs.badgeEl = nextBadge;
      inspectorRefs.lastState = lease.state;
    }
    const eventsLabel = `Exec & Egress Audit (${recentEvents.length})`;
    if (inspectorRefs.eventsTabBtn.textContent !== eventsLabel) {
      inspectorRefs.eventsTabBtn.textContent = eventsLabel;
    }
    if (activeTab === 'events') {
      const sig = eventsSignature(recentEvents);
      if (inspectorRefs.lastEventsSig !== sig) {
        inspectorRefs.lastEventsSig = sig;
        renderEventsTab(inspectorRefs.tabContent, recentEvents);
      }
    }
  }

  function renderInspector(detail) {
    const { lease, profile, recentEvents = [] } = detail;
    const card = el('section', 'card stack');
    const metaEl = el('small', 'muted', `${lease.sandboxId} · backend=${lease.backend} · host=${lease.hostNode} · migrations=${lease.migrationCount ?? 0}`);
    const badgeEl = stateBadge(lease.state);

    const header = el('div', 'row sbx-inspector-head',
      el('div', '',
        el('h2', '', `${lease.agentName} · ${lease.threadKey}`),
        metaEl),
      badgeEl);

    const tabs = el('div', 'row sbx-tabs');
    const tabContent = el('div', 'stack sbx-tab-body');
    const tabButtons = new Map();

    function switchTab(id) {
      activeTab = id;
      for (const [tid, b] of tabButtons) b.className = tid === id ? 'primary' : '';
      renderActiveTab();
    }

    function renderActiveTab() {
      const d = currentDetail || detail;
      const curLease = d.lease;
      const curEvents = d.recentEvents ?? [];
      tabContent.replaceChildren();
      if (activeTab === 'files') {
        void renderFilesTab(tabContent, curLease);
      } else if (activeTab === 'events') {
        if (inspectorRefs) inspectorRefs.lastEventsSig = eventsSignature(curEvents);
        renderEventsTab(tabContent, curEvents);
      } else if (activeTab === 'profile') {
        renderProfileTab(tabContent, curLease, d.profile);
      } else if (activeTab === 'lifecycle') {
        renderLifecycleTab(tabContent, curLease);
      }
    }

    for (const [id, label] of [
      ['files', 'Workspace Files'],
      ['events', `Exec & Egress Audit (${recentEvents.length})`],
      ['profile', 'Profile & Security'],
      ['lifecycle', 'Lifecycle Controls'],
    ]) {
      const btn = button(label, () => switchTab(id), activeTab === id ? 'primary' : '');
      tabButtons.set(id, btn);
      tabs.append(btn);
    }

    inspectorRefs = {
      key: `${lease.agentName}::${lease.threadKey}`,
      metaEl,
      badgeEl,
      lastState: lease.state,
      eventsTabBtn: tabButtons.get('events'),
      tabContent,
      lastEventsSig: '',
    };

    renderActiveTab();
    card.append(header, tabs, tabContent);
    inspectorHost.replaceChildren(card);
  }

  async function renderFilesTab(container, lease) {
    const crumbs = el('div', 'row sbx-crumbs',
      el('code', '', `/workspace/${currentPath === '.' ? '' : currentPath}`),
      currentPath !== '.' ? button('Up', () => {
        const parts = currentPath.split('/').filter(Boolean);
        parts.pop();
        currentPath = parts.length ? parts.join('/') : '.';
        void renderFilesTab(container, lease);
      }) : null,
      button('Refresh Files', () => {
        void renderFilesTab(container, lease);
      }));
    const listWrap = el('div', 'stack', el('p', 'muted', 'Loading workspace files…'));
    const previewWrap = el('div', 'sbx-preview');
    container.replaceChildren(crumbs, listWrap, previewWrap);

    try {
      const data = await api.listSandboxFiles(org.id, lease.agentName, lease.threadKey, currentPath, signal);
      signal?.throwIfAborted();
      const entries = data?.entries ?? [];
      listWrap.replaceChildren();
      if (!entries.length) {
        listWrap.append(el('p', 'muted', 'Workspace directory is empty.'));
        return;
      }
      const tbl = el('table', 'sbx-table');
      tbl.append(el('thead', '', el('tr', '',
        el('th', '', 'Path'), el('th', '', 'Type'), el('th', '', 'Size'), el('th', '', 'Actions'))));
      const tbody = el('tbody', '');
      for (const entry of entries) {
        const actions = el('div', 'row');
        if (entry.isDirectory) {
          actions.append(button('Open', () => {
            currentPath = entry.path;
            void renderFilesTab(container, lease);
          }));
        } else {
          actions.append(button('Preview', async () => {
            previewWrap.replaceChildren(el('p', 'muted', `Reading ${entry.path}…`));
            try {
              const text = await api.readSandboxFileText(org.id, lease.agentName, lease.threadKey, entry.path, signal);
              previewWrap.replaceChildren(
                el('div', 'row sbx-preview-head', el('strong', '', entry.path), el('small', 'muted', formatBytes(entry.sizeBytes))),
                el('pre', 'sbx-code', text));
            } catch (err) {
              previewWrap.replaceChildren(el('p', 'danger', `Preview failed: ${err.message}`));
            }
          }));
          const dl = el('a', 'button', 'Download');
          dl.href = api.sandboxFileUrl(org.id, lease.agentName, lease.threadKey, entry.path, true);
          dl.setAttribute('download', '');
          actions.append(dl);
        }
        tbody.append(el('tr', '',
          el('td', '', el('code', '', entry.path), entry.readOnly ? el('span', 'badge muted', 'RO') : null),
          el('td', '', entry.isDirectory ? 'dir' : 'file'),
          el('td', '', entry.isDirectory ? '—' : formatBytes(entry.sizeBytes)),
          el('td', '', actions)));
      }
      tbl.append(tbody);
      listWrap.append(tbl);
    } catch (err) {
      if (err?.name === 'AbortError' || signal?.aborted) return;
      listWrap.replaceChildren(el('p', 'muted', `Unable to browse workspace: ${err.message}`));
    }
  }

  function renderEventsTab(container, events) {
    if (!events.length) {
      container.replaceChildren(el('p', 'muted', 'No sandbox exec, egress, or identity events recorded yet.'));
      return;
    }
    const tbl = el('table', 'sbx-table');
    tbl.append(el('thead', '', el('tr', '',
      el('th', '', 'Time'), el('th', '', 'Kind'), el('th', '', 'Summary'))));
    const tbody = el('tbody', '');
    for (const ev of [...events].reverse()) {
      const cls = ev.kind === 'egress_deny' ? 'badge danger'
        : ev.kind === 'egress_allow' || ev.kind === 'identity_mint' ? 'badge sbx-running'
        : 'badge muted';
      tbody.append(el('tr', '',
        el('td', '', el('small', 'muted', formatTime(ev.timestampUtc))),
        el('td', '', el('span', cls, ev.kind)),
        el('td', '', el('code', '', ev.summary))));
    }
    tbl.append(tbody);
    container.replaceChildren(tbl);
  }

  function renderProfileTab(container, lease, profile) {
    if (!profile) {
      container.append(el('p', 'muted', `Profile '${lease.profileName}' details are not available on this host.`));
      return;
    }
    container.append(el('pre', 'sbx-code', JSON.stringify(profile, null, 2)));
  }

  function renderLifecycleTab(container, lease) {
    const actions = el('div', 'row');
    actions.append(button('Snapshot Now', async () => {
      const ok = await confirmAction({
        title: 'Snapshot sandbox workspace',
        detail: `Create a durable snapshot/archive for ${lease.agentName} / ${lease.threadKey}?`,
        action: 'Snapshot',
        context: lease.sandboxId,
      });
      if (!ok) return;
      try {
        await api.snapshotSandbox(org.id, lease.agentName, lease.threadKey, signal);
        notify(`Snapshotted ${lease.sandboxId}.`);
        await loadInventory({ force: true });
        await loadInspector({ background: true });
      } catch (err) {
        notify(`Snapshot failed: ${err.message}`);
      }
    }, 'primary'));

    actions.append(button('Revoke Identity Leases', async () => {
      const ok = await confirmAction({
        title: 'Revoke active proxy & cloud identity tokens',
        detail: `Immediately invalidate active egress proxy and cloud STS leases for ${lease.agentName} / ${lease.threadKey}?`,
        action: 'Revoke Tokens',
        context: lease.sandboxId,
        danger: true,
      });
      if (!ok) return;
      try {
        await api.revokeSandboxIdentity(org.id, lease.agentName, lease.threadKey, signal);
        notify(`Revoked active identity leases for ${lease.sandboxId}.`);
        await loadInspector({ background: true });
      } catch (err) {
        notify(`Revoke failed: ${err.message}`);
      }
    }));

    actions.append(button('Stop & Purge Workspace', async () => {
      const ok = await confirmAction({
        title: 'Destroy & purge sandbox',
        detail: `Stop container/claim and permanently delete persisted workspace state for ${lease.agentName} / ${lease.threadKey}?`,
        action: 'Purge Sandbox',
        context: lease.sandboxId,
        danger: true,
      });
      if (!ok) return;
      try {
        await api.destroySandbox(org.id, lease.agentName, lease.threadKey, true, signal);
        notify(`Purged ${lease.sandboxId}.`);
        selectedAgent = null;
        selectedThread = null;
        currentDetail = null;
        inspectorRefs = null;
        await loadInventory({ force: true });
        inspectorHost.replaceChildren();
      } catch (err) {
        notify(`Purge failed: ${err.message}`);
      }
    }, 'danger'));

    container.append(
      el('p', 'muted', 'Mutating lifecycle actions require administrator authorization when admin auth is enabled.'),
      actions);
  }

  async function loadInventory({ force = false } = {}) {
    const data = await api.listSandboxes(org.id, { q: filterQuery, state: filterState }, signal);
    signal?.throwIfAborted();
    const s = data?.summary ?? {};
    const rows = data?.sandboxes ?? [];
    const sig = JSON.stringify([data?.backend, data?.backendDescription, s, selectedAgent, selectedThread, rows.map(r => [r.agentName, r.threadKey, r.profileName, r.state, r.hostNode, r.migrationCount, r.lastActiveUtc])]);
    if (!force && sig === lastInventorySig) return;
    lastInventorySig = sig;

    summaryRow.replaceChildren(
      metric('Backend', data?.backend || 'disabled'),
      metric('Total Leases', String(s.total ?? 0)),
      metric('Running', String(s.running ?? 0)),
      metric('Snapshotted', String(s.snapshotted ?? 0)),
      metric('Migrated', String(s.migrated ?? 0)),
      metric('Egress Denied', String(s.egressDenied ?? 0)));

    listCard.querySelector('.sbx-head small').textContent = data?.backendDescription || '';
    if (!rows.length) {
      tableHost.replaceChildren(el('p', 'muted', 'No active or persisted sandboxes match the current filter.'));
      return;
    }

    const tbl = el('table', 'sbx-table');
    tbl.append(el('thead', '', el('tr', '',
      el('th', '', 'Agent'), el('th', '', 'Thread Key'), el('th', '', 'Profile'),
      el('th', '', 'State'), el('th', '', 'Host Node'), el('th', '', 'Migrations'),
      el('th', '', 'Last Active'), el('th', '', ''))));
    const tbody = el('tbody', '');
    for (const row of rows) {
      const isSelected = row.agentName === selectedAgent && row.threadKey === selectedThread;
      const tr = el('tr', isSelected ? 'sbx-selected' : '',
        el('td', '', el('strong', '', row.agentName)),
        el('td', '', el('code', '', row.threadKey)),
        el('td', '', row.profileName || '—'),
        el('td', '', stateBadge(row.state)),
        el('td', '', el('code', '', row.hostNode || '—')),
        el('td', '', String(row.migrationCount ?? 0)),
        el('td', '', el('small', 'muted', formatTime(row.lastActiveUtc))),
        el('td', '', button('Inspect', () => {
          selectedAgent = row.agentName;
          selectedThread = row.threadKey;
          currentPath = '.';
          void loadInventory();
          void loadInspector({ background: false });
        }, isSelected ? 'primary' : '')));
      tbody.append(tr);
    }
    tbl.append(tbody);
    tableHost.replaceChildren(tbl);
  }

  async function refreshNow(background) {
    if (refreshInFlight) {
      refreshQueued = true;
      return;
    }
    refreshInFlight = true;
    try {
      await loadInventory();
      if (selectedKey()) await loadInspector({ background });
    } finally {
      refreshInFlight = false;
      if (refreshQueued && !livePaused && !signal?.aborted) {
        refreshQueued = false;
        scheduleBackgroundRefresh(false);
      }
    }
  }

  function scheduleBackgroundRefresh(immediate = false) {
    if (livePaused || signal?.aborted) return;
    if (immediate) {
      if (refreshTimer) { clearTimeout(refreshTimer); refreshTimer = null; }
      void refreshNow(true);
      return;
    }
    if (refreshTimer) return;
    refreshTimer = setTimeout(() => {
      refreshTimer = null;
      if (!livePaused && !signal?.aborted) void refreshNow(true);
    }, 1500);
  }

  searchInput.oninput = () => { filterQuery = searchInput.value; void loadInventory({ force: true }); };
  stateSelect.onchange = () => { filterState = stateSelect.value; void loadInventory({ force: true }); };

  await loadInventory({ force: true });
  if (selectedKey()) await loadInspector({ background: false });

  return async frames => {
    if (livePaused) return true;
    if (frames.some(f => f.eventType === 'resync' || f.eventType === 'sandbox_event')) {
      scheduleBackgroundRefresh(false);
    }
    return true;
  };
}
