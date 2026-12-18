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
  filterBar.append(searchInput, stateSelect);

  const tableHost = el('div', 'sbx-table-host');
  const inspectorHost = el('div', 'sbx-inspector');
  const listCard = el('section', 'card stack',
    el('div', 'row sbx-head', el('h2', '', 'Active & Persisted Sandboxes'), el('small', 'muted', '')),
    filterBar,
    tableHost);
  root.append(summaryRow, listCard, inspectorHost);

  async function loadInspector() {
    if (!selectedAgent || !selectedThread) {
      inspectorHost.replaceChildren();
      return;
    }
    inspectorHost.replaceChildren(el('section', 'card', el('p', 'muted', `Loading sandbox ${selectedAgent} / ${selectedThread}…`)));
    try {
      const detail = await api.getSandbox(org.id, selectedAgent, selectedThread, signal);
      signal?.throwIfAborted();
      renderInspector(detail);
    } catch (err) {
      inspectorHost.replaceChildren(el('section', 'card', el('p', 'danger', `Failed to inspect sandbox: ${err.message}`)));
    }
  }

  function renderInspector(detail) {
    const { lease, profile, recentEvents = [] } = detail;
    const card = el('section', 'card stack');

    const header = el('div', 'row sbx-inspector-head',
      el('div', '',
        el('h2', '', `${lease.agentName} · ${lease.threadKey}`),
        el('small', 'muted', `${lease.sandboxId} · backend=${lease.backend} · host=${lease.hostNode} · migrations=${lease.migrationCount ?? 0}`)),
      stateBadge(lease.state));

    const tabs = el('div', 'row sbx-tabs');
    const tabContent = el('div', 'stack sbx-tab-body');

    for (const [id, label] of [
      ['files', 'Workspace Files'],
      ['events', `Exec & Egress Audit (${recentEvents.length})`],
      ['profile', 'Profile & Security'],
      ['lifecycle', 'Lifecycle Controls'],
    ]) {
      const btn = button(label, () => {
        activeTab = id;
        renderInspector(detail);
      }, activeTab === id ? 'primary' : '');
      tabs.append(btn);
    }

    if (activeTab === 'files') {
      renderFilesTab(tabContent, lease);
    } else if (activeTab === 'events') {
      renderEventsTab(tabContent, recentEvents);
    } else if (activeTab === 'profile') {
      renderProfileTab(tabContent, lease, profile);
    } else if (activeTab === 'lifecycle') {
      renderLifecycleTab(tabContent, lease);
    }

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
        renderFilesTab(container, lease);
      }) : null);
    const listWrap = el('div', 'stack');
    const previewWrap = el('div', 'sbx-preview');
    container.replaceChildren(crumbs, listWrap, previewWrap);

    try {
      const data = await api.listSandboxFiles(org.id, lease.agentName, lease.threadKey, currentPath, signal);
      signal?.throwIfAborted();
      const entries = data?.entries ?? [];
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
            renderFilesTab(container, lease);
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
      listWrap.append(el('p', 'muted', `Unable to browse workspace: ${err.message}`));
    }
  }

  function renderEventsTab(container, events) {
    if (!events.length) {
      container.append(el('p', 'muted', 'No sandbox exec, egress, or identity events recorded yet.'));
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
    container.append(tbl);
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
        await loadInventory();
        await loadInspector();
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
        await loadInspector();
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
        await loadInventory();
        inspectorHost.replaceChildren();
      } catch (err) {
        notify(`Purge failed: ${err.message}`);
      }
    }, 'danger'));

    container.append(
      el('p', 'muted', 'Mutating lifecycle actions require administrator authorization when admin auth is enabled.'),
      actions);
  }

  async function loadInventory() {
    const data = await api.listSandboxes(org.id, { q: filterQuery, state: filterState }, signal);
    signal?.throwIfAborted();
    const s = data?.summary ?? {};
    summaryRow.replaceChildren(
      metric('Backend', data?.backend || 'disabled'),
      metric('Total Leases', String(s.total ?? 0)),
      metric('Running', String(s.running ?? 0)),
      metric('Snapshotted', String(s.snapshotted ?? 0)),
      metric('Migrated', String(s.migrated ?? 0)),
      metric('Egress Denied', String(s.egressDenied ?? 0)));

    listCard.querySelector('.sbx-head small').textContent = data?.backendDescription || '';
    const rows = data?.sandboxes ?? [];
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
          loadInventory();
          loadInspector();
        }, isSelected ? 'primary' : '')));
      tbody.append(tr);
    }
    tbl.append(tbody);
    tableHost.replaceChildren(tbl);
  }

  searchInput.oninput = () => { filterQuery = searchInput.value; loadInventory(); };
  stateSelect.onchange = () => { filterState = stateSelect.value; loadInventory(); };

  await loadInventory();
  if (selectedAgent && selectedThread) await loadInspector();

  return async frames => {
    if (frames.some(f => f.eventType === 'resync' || f.eventType === 'sandbox_event')) {
      await loadInventory();
      if (selectedAgent && selectedThread) await loadInspector();
    }
    return true;
  };
}
