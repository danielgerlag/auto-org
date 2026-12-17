import { button, el, json } from './ui.js';

function flightKind({ eventType, payload }) {
  return eventType === 'flight' ? payload?.data?.eventKind ?? payload?.data?.event_kind : null;
}

export function roleTaskChanged(event) {
  return event.eventType.startsWith('role_task_') || /^ROLE_TASK_/.test(flightKind(event));
}

export async function readRoleTasks({ api, org, signal }) {
  if (api.info.mode === 'visualizer' && !api.has('roleTaskQueue')) return api.snapshot(org.id, signal);
  const path = api.has('roleTaskQueue') ? '/api/role-tasks/pending' : api.path(org.id, 'role-tasks/pending');
  const { pending, mode } = await api.get(path, signal);
  if (!Array.isArray(pending)) throw new Error('Invalid role tasks response');
  return { pendingRoleTasks: pending, roleTaskMode: mode };
}

export function queueChanged(event) {
  return event.eventType === 'ingress_queue' || event.eventType.startsWith('inbox_') ||
    /^INGRESS_(QUEUED|COMPLETED|FAILED|RETRY|DEAD|HANDOFF|CANCELLED|REQUEUED)$/.test(flightKind(event));
}

export function inboxEventKey(event, orgId, api) {
  if (event.eventType === 'resync' || event.eventType === 'deployment') return event.eventType;
  const local = event.orgId == null || event.orgId === orgId;
  if (roleTaskChanged(event) && api.has('roleTasks'))
    return local ? 'roleTasks' : api.info.mode === 'control' && 'other-role-tasks';
  if (!local) return false;
  if (queueChanged(event)) return api.has('inbox') && 'queue';
  if (!api.has('memories')) return false;
  if (event.eventType === 'memory_state') {
    const value = event.payload?.data;
    return `memory:${value?.storeName ?? value?.store}`;
  }
  return /^MEMORY_(PROPOSE|CURATED)$/.test(flightKind(event)) && 'memory-changed';
}

export function memoryChanges(events) {
  const changes = events.filter(e => e.eventType === 'memory_state').map(e => e.payload?.data);
  if (!changes.length && events.some(e => /^MEMORY_(PROPOSE|CURATED)$/.test(flightKind(e)))) return [null];
  return changes;
}

function link(label, page, org, params = {}) {
  const node = el('a', '', label);
  node.href = `#${page}?${new URLSearchParams({ org, ...params })}`;
  return node;
}

function execution({ api, org }, correlation) {
  if (!correlation) return null;
  return el('div', 'row', el('code', 'muted', correlation),
    api.has('flights') ? link('View flight', 'flights', org.id, { correlation }) : null);
}

function details(label, value) {
  return el('details', '', el('summary', '', label), json(value));
}

function section(title, items, empty, extra) {
  return el('section', 'card stack inbox-section',
    el('div', 'row', el('h2', '', title), el('span', 'badge', items.length), extra),
    ...(items.length ? items : [el('p', 'muted', empty)]));
}

function problem(message) {
  const node = el('p', 'danger', message);
  node.setAttribute('role', 'alert');
  return node;
}

function actions(ctx, kind, subject, options) {
  const { signal, org, notify, update } = ctx;
  const error = problem('');
  const group = el('div', 'row inbox-actions');
  group.tabIndex = -1;
  const controls = options.map(([label, style, run]) => button(label, async () => {
    if (signal.aborted || ctx.busy) return;
    ctx.busy = true;
    for (const control of controls) control.disabled = true;
    error.textContent = '';
    try {
      if (!await ctx.confirmAction({ context: org.name || org.id, title: `${label} ${kind}?`,
        detail: subject, action: label === 'Cancel' ? 'Cancel delivery' : label, danger: style === 'danger' })) return;
      group.focus({ preventScroll: true });
      const result = await run();
      if (signal.aborted) return;
      if (result?.ok === false || result?.resolved === false || result?.applied === false)
        throw new Error(result.error || 'The server did not apply this action.');
      notify(`${label} submitted for ${subject}`);
      if (kind === 'role task') ctx.refreshRoleTasks = true;
      else ctx.resync = true;
    } catch (err) {
      if (signal.aborted) return;
      error.textContent = `${label} failed: ${err.message}`;
    } finally {
      ctx.busy = false;
      try {
        if (!signal.aborted && (ctx.resync || ctx.refreshRoleTasks))
          await update([{ eventType: ctx.resync ? 'resync' : 'role_task_resolved', orgId: org.id }]);
      } finally {
        for (const control of controls) control.disabled = false;
      }
    }
  }, style));
  group.append(...controls, error);
  return group;
}

function row(key, value, ...content) {
  const article = el('article', 'inbox-item', ...content);
  article.itemKey = key;
  article.version = JSON.stringify(value);
  return article;
}

function responseState(request, mode, now) {
  if (mode === 'webhook') return 'Awaiting webhook response';
  if (request.resolving) return 'Response in progress';
  if (Date.parse(request.expiresAt) <= now) return 'Expired';
  if (!request.taskId) return 'Missing task ID';
  return null;
}

function buildResponseForm(ctx, request, state, mode) {
  const { api, org, signal } = ctx;
  const { taskId, taskName, actorName, actorKey, roleName, schema } = request;
  const subject = [taskName || actorName, actorKey, roleName, `Task ${taskId}`].filter(Boolean).join(' · ');
  const responseFields = schema?.responseFields ?? [{ name: 'approved', type: 'Bool', optional: false }];

  function submit(response) {
    const reason = responseState(request, mode, Date.now());
    if (reason) throw new Error(reason);
    return api.respondRoleTask(org.id, taskId, response, signal);
  }

  if (state) return el('span', 'badge', state);

  // Fast one-click UX for binary approval tasks (1 Bool + optional single Str field)
  const requiredFields = responseFields.filter(f => !f.optional);
  const optionalStr = responseFields.length === 2 ? responseFields.find(f => f.optional && f.type === 'Str') : null;
  if (requiredFields.length === 1 && requiredFields[0].type === 'Bool' && (responseFields.length === 1 || optionalStr)) {
    const boolName = requiredFields[0].name;
    let noteInput = null;
    const wrap = el('div', 'stack');
    if (optionalStr) {
      noteInput = el('input');
      noteInput.type = 'text';
      noteInput.placeholder = `${optionalStr.name} (optional)`;
      noteInput.setAttribute('aria-label', optionalStr.name);
      wrap.append(el('label', 'stack', el('small', '', `${optionalStr.name} (optional)`), noteInput));
    }
    const buildPayload = val => {
      const p = { [boolName]: val };
      if (optionalStr && noteInput?.value) p[optionalStr.name] = noteInput.value;
      return p;
    };
    wrap.append(actions(ctx, 'role task', subject, [
      ['Approve', 'primary', () => submit(buildPayload(true))],
      ['Reject', 'danger', () => submit(buildPayload(false))],
    ]));
    return wrap;
  }

  // Fast choice buttons for a single required enum field (<= 5 options) + optional Str
  if (requiredFields.length === 1 && Array.isArray(requiredFields[0].options) && requiredFields[0].options.length <= 5 && (responseFields.length === 1 || optionalStr)) {
    const enumField = requiredFields[0];
    let noteInput = null;
    const wrap = el('div', 'stack');
    if (optionalStr) {
      noteInput = el('input');
      noteInput.type = 'text';
      noteInput.placeholder = `${optionalStr.name} (optional)`;
      noteInput.setAttribute('aria-label', optionalStr.name);
      wrap.append(el('label', 'stack', el('small', '', `${optionalStr.name} (optional)`), noteInput));
    }
    const buildPayload = choice => {
      const p = { [enumField.name]: choice };
      if (optionalStr && noteInput?.value) p[optionalStr.name] = noteInput.value;
      return p;
    };
    wrap.append(actions(ctx, 'role task', subject, enumField.options.map((opt, idx) => [
      opt, idx === 0 ? 'primary' : '', () => submit(buildPayload(opt)),
    ])));
    return wrap;
  }

  // General schema-driven form (open-ended text, numeric, enum selects, multi-field forms)
  const form = el('div', 'stack');
  const getters = [];
  for (const field of responseFields) {
    let input;
    if (Array.isArray(field.options) && field.options.length) {
      input = el('select');
      for (const opt of field.options) input.append(Object.assign(el('option', '', opt), { value: opt }));
      if (field.defaultValue != null) input.value = String(field.defaultValue);
      getters.push(() => [field.name, input.value]);
    } else if (field.type === 'Bool') {
      input = el('select');
      input.append(Object.assign(el('option', '', 'true'), { value: 'true' }), Object.assign(el('option', '', 'false'), { value: 'false' }));
      if (field.defaultValue != null) input.value = String(field.defaultValue);
      getters.push(() => [field.name, input.value === 'true']);
    } else if (field.type === 'Int' || field.type === 'Float' || field.type === 'Double' || field.type === 'Decimal') {
      input = el('input');
      input.type = 'number';
      input.step = field.type === 'Int' ? '1' : 'any';
      if (field.defaultValue != null) input.value = String(field.defaultValue);
      getters.push(() => {
        const raw = input.value.trim();
        if (raw === '') {
          if (field.optional) return [field.name, field.defaultValue ?? 0];
          throw new Error(`Field '${field.name}' is required.`);
        }
        const n = Number(raw);
        if (!Number.isFinite(n) || (field.type === 'Int' && !Number.isInteger(n))) {
          throw new Error(`Field '${field.name}' must be a valid ${field.type}.`);
        }
        return [field.name, n];
      });
    } else {
      input = el('textarea');
      input.rows = 3;
      input.placeholder = field.optional ? `${field.name} (optional)` : `Enter ${field.name}…`;
      if (field.defaultValue != null) input.value = String(field.defaultValue);
      getters.push(() => {
        if (!input.value && !field.optional) throw new Error(`Field '${field.name}' is required.`);
        return [field.name, input.value];
      });
    }
    input.setAttribute('aria-label', field.name);
    form.append(el('label', 'stack', el('small', '', `${field.name} (${field.type}${field.optional ? ', optional' : ''})`), input));
  }
  form.append(actions(ctx, 'role task', subject, [
    ['Submit response', 'primary', () => {
      const payload = Object.fromEntries(getters.map(g => g()));
      return submit(payload);
    }],
  ]));
  return form;
}

function roleTaskDetail(ctx, request, state, mode) {
  const { actorName, actorKey, taskId, roleName, taskName, correlationId, requestedAt, expiresAt, contextArgs, schema, actorStateSnapshot } = request;
  const facts = el('dl', 'approval-facts');
  function fact(name, value) {
    if (value != null && value !== '') facts.append(el('dt', '', name), el('dd', '', String(value)));
  }
  fact('Task', taskId);
  fact('Type', taskName);
  fact('Actor', actorName);
  fact('Actor key', actorKey);
  fact('Requested', requestedAt);
  fact('Expires', expiresAt);

  const ctxEntries = Object.entries(contextArgs ?? {});
  const ctxList = el('dl', 'approval-facts');
  for (const [k, v] of ctxEntries)
    ctxList.append(el('dt', '', k), el('dd', '', String(v).length > 180 ? `${String(v).slice(0, 180)}…` : String(v)));

  const fields = Object.entries(actorStateSnapshot ?? {}).filter(([, value]) => value == null || typeof value !== 'object');
  const snapshot = el('dl', 'approval-facts');
  for (const [key, value] of fields.slice(0, 8))
    snapshot.append(el('dt', '', key), el('dd', '', String(value).length > 180 ? `${String(value).slice(0, 180)}…` : String(value)));

  const evidence = details('Full role task payload', request);
  const review = el('article', 'stack inbox-body approval-review',
    el('div', 'row', el('h3', '', taskName || actorName || 'Role task'), el('span', 'badge inbox-role', roleName || 'Role')),
    schema?.prompt ? el('p', '', schema.prompt) : null,
    facts, execution(ctx, correlationId),
    ctxEntries.length ? el('div', 'stack approval-snapshot', el('h4', '', 'Task context'), ctxList) : null,
    !ctxEntries.length && fields.length ? el('div', 'stack approval-snapshot', el('h4', '', 'Actor state at assignment'), snapshot) : null,
    evidence,
    buildResponseForm(ctx, request, state, mode));
  return review;
}

function roleTaskQueue(ctx) {
  const size = 25;
  const count = el('span', 'badge'), modeLabel = el('small'), range = el('small');
  const search = el('input');
  search.type = 'search';
  search.placeholder = 'Search task, actor, key or correlation';
  search.setAttribute('aria-label', 'Search role tasks');
  const role = el('select');
  role.setAttribute('aria-label', 'Role filter');
  const actionable = el('input');
  actionable.type = 'checkbox';
  const filters = el('div', 'row approval-filters', search, role, el('label', 'row', actionable, 'Ready for response'));
  const list = el('div', 'approval-list'), detail = el('div', 'approval-detail');
  const previous = button('Previous', () => move(-1));
  const next = button('Next', () => move(1));
  const pager = el('div', 'row approval-pager', previous, range, next);
  const empty = el('p', 'muted');
  const desk = el('div', 'approval-desk', el('div', 'approval-queue', list, pager), detail);
  const panel = el('section', 'card stack inbox-section approval-panel',
    el('div', 'row', el('h2', '', 'Pending role tasks'), count, modeLabel), filters, empty, desk);
  let requests = [], mode, selected, page = 0, version;

  function move(delta) {
    page += delta;
    selected = undefined;
    draw();
    list.scrollTop = 0;
  }
  search.oninput = role.onchange = actionable.onchange = () => {
    page = 0;
    move(0);
  };
  function draw() {
    const focus = [...list.children].indexOf(document.activeElement);
    const term = (search.value || '').trim().toLowerCase();
    const matches = requests.filter(item => (!role.value || role.value === item.request.roleName) &&
      (!actionable.checked || !item.state) && item.text.includes(term));
    filters.hidden = !requests.length && !term && !role.value && !actionable.checked;
    desk.hidden = !matches.length;
    empty.hidden = !!matches.length;
    empty.textContent = matches.length ? '' : requests.length ? 'No role tasks match these filters.' : 'No role tasks waiting for a response.';
    const index = selected == null ? -1 : matches.findIndex(item => item.request.taskId === selected);
    page = index >= 0 ? Math.floor(index / size) : Math.max(0, Math.min(page, Math.ceil(matches.length / size) - 1));
    const start = page * size;
    const visible = matches.slice(start, start + size);
    const current = index >= 0 ? matches[index] : visible[0];
    selected = current?.request.taskId;
    previous.disabled = !page;
    next.disabled = start + size >= matches.length;
    pager.hidden = matches.length <= size;
    range.textContent = `${start + 1}–${start + visible.length} of ${matches.length}`;
    const rows = visible.map(item => {
      const { actorName, actorKey, taskId, taskName, roleName, expiresAt, correlationId } = item.request;
      const choice = button('', () => {
        selected = taskId;
        draw();
        if (globalThis.matchMedia?.('(max-width: 760px)').matches) detail.scrollIntoView({ block: 'nearest' });
      }, 'approval-choice');
      const deadline = Number.isFinite(item.deadline) ? new Date(item.deadline).toLocaleString(undefined,
        { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : expiresAt;
      choice.append(el('strong', '', taskName || actorName || taskId || 'Role task'),
        el('span', 'inbox-role', roleName || 'Role'),
        el('small', '', actorKey || correlationId || taskId),
        el('small', item.due ? 'approval-due' : '', item.state || (deadline ? `Due ${deadline}` : 'Pending')));
      choice.title = [taskName, actorName, actorKey, taskId, roleName, expiresAt].filter(Boolean).join(' · ');
      choice.setAttribute('aria-pressed', String(item === current));
      return choice;
    });
    list.replaceChildren(...rows);
    if (focus >= 0) rows[visible.indexOf(current)]?.focus({ preventScroll: true });
    const nextVersion = current && JSON.stringify([current.request, current.state, mode]);
    if (nextVersion !== version) {
      detail.replaceChildren(...(current ? [roleTaskDetail(ctx, current.request, current.state, mode)] : []));
      version = nextVersion;
    }
  }
  return ({ pendingRoleTasks, roleTaskMode }) => {
    const now = Date.now();
    const roles = new Set();
    mode = roleTaskMode;
    modeLabel.textContent = mode || '';
    requests = (pendingRoleTasks ?? []).map(request => {
      const { actorName, actorKey, taskId, taskName, roleName, correlationId, expiresAt } = request;
      if (roleName) roles.add(roleName);
      const state = responseState(request, mode, now);
      const deadline = Date.parse(expiresAt);
      return { request, state, due: !state && deadline - now <= 3600000,
        deadline: Number.isFinite(deadline) ? deadline : Infinity,
        text: [taskName, actorName, actorKey, taskId, roleName, correlationId].join(' ').toLowerCase() };
    });
    requests.sort((a, b) => Number(!!a.state) - Number(!!b.state) || a.deadline - b.deadline);
    const due = requests.filter(item => item.due).length;
    count.textContent = due ? `${requests.length} · ${due} due within 1h` : String(requests.length);
    const filter = role.children.length ? role.value : ctx.params.get('role') || '';
    if (filter) roles.add(filter);
    role.replaceChildren(...['', ...[...roles].sort()].map(value => Object.assign(el('option', '', value || 'All roles'), { value })));
    role.value = filter;
    draw();
    return panel;
  };
}

function proposals(ctx, memories) {
  const { api, org, signal } = ctx;
  const stores = Object.entries(memories);
  const items = stores.flatMap(([name, { staged = [], conditionalCuration }]) => {
    return staged.map(({ proposedBy, entry }, index) => {
      async function curate(action) {
        const result = await api.curate(org.id, name, index, action, { proposedBy, entry }, signal);
        if (action === 'promote' && result.promoted === 0)
          throw new Error('Nothing was promoted. Refresh to check the proposal.');
        return result;
      }
      return row(JSON.stringify([name, index]), [proposedBy, entry, conditionalCuration],
        el('div', 'stack inbox-body',
          el('div', 'row', el('h3', '', name), el('small', '', `Proposed by ${proposedBy}`)), json(entry)),
        conditionalCuration !== true ? el('small', 'muted', 'Read only · Store cannot verify proposal identity.') :
        actions(ctx, 'proposal', `${name} · Proposal #${index + 1} by ${proposedBy}`, [
          ['Promote', 'primary', () => curate('promote')], ['Discard', 'danger', () => curate('discard')],
        ]));
    });
  });
  return section('Memory proposals', items, stores.length || api.has('bootstrap') || api.has('topology')
    ? 'No staged proposals.' : 'This host does not list memory stores.');
}

function queue(ctx, { entries, nextCursor }) {
  const { api, org, signal, params } = ctx;
  const items = entries.map(entry => {
    const { envelopeId, status, target, msgType, attempts, lastError, correlationId } = entry;
    const change = action => api.post(api.path(org.id, `inbox/${encodeURIComponent(envelopeId)}/${action}`), {}, signal);
    const option = status === 'dead' ? ['Requeue', '', () => change('requeue')] :
      status === 'queued' ? ['Cancel', 'danger', () => change('cancel')] : null;
    return row(envelopeId, entry,
      el('div', 'stack inbox-body',
        el('div', 'row', el('h3', '', msgType, ' → ', target),
          el('span', status === 'dead' ? 'badge danger' : 'badge', status),
          el('small', '', `Attempts: ${attempts}`)),
        execution(ctx, correlationId),
        lastError && el('p', 'danger', lastError),
        details(`Envelope · ${envelopeId}`, entry)),
      option && envelopeId ? actions(ctx, 'delivery', `${msgType} → ${target} · Envelope ${envelopeId}`, [option]) : null);
  });
  const panel = section('Durable inbox', items, 'No entries on this page.', el('small', '', 'Current page'));
  if (nextCursor || params.has('cursor')) panel.append(el('div', 'row',
    params.has('cursor') ? link('First page', 'inbox', org.id) : null,
    nextCursor && link('Next page', 'inbox', org.id, { cursor: nextCursor })));
  return panel;
}

function otherOrganizations({ org, orgs }, { pending }) {
  const counts = new Map();
  for (const { orgId } of pending) {
    if (orgId !== org?.id) counts.set(orgId, (counts.get(orgId) || 0) + 1);
  }
  const links = orgs.filter(item => counts.has(item.id)).map(item =>
    link(`${item.name || item.id} · ${counts.get(item.id)} pending`, 'inbox', item.id));
  return el('aside', 'card row inbox-section', el('h2', '', 'Other organizations'),
    ...(links.length ? links : [el('span', 'muted', 'No other pending role tasks.')]));
}

function reconcile(panel, next) {
  panel.children[1]?.remove();
  const current = panel.children[0];
  if (current === next) return;
  if (!current || current.tagName !== next.tagName) {
    panel.replaceChildren(next);
    return;
  }
  const old = new Map([...current.children].map(node => [node.itemKey ?? node.href, node]));
  const items = [...next.children];
  for (const [index, item] of items.entries()) {
    const key = item.itemKey ?? item.href;
    const existing = key == null ? current.children[index] : old.get(key);
    if (existing && key != null && existing.version === item.version) {
      if (item.href) existing.textContent = item.textContent;
      items[index] = existing;
    } else if (existing?.itemKey != null && existing.itemKey === item.itemKey) {
      const details = existing.querySelector('details');
      if (details) {
        const fresh = item.querySelector('details');
        details.querySelector('pre').textContent = fresh.querySelector('pre').textContent;
        const body = existing.children[0];
        for (const child of [...body.children]) if (child !== details) child.remove();
        for (const child of [...item.children[0].children]) if (child !== fresh) body.insertBefore(child, details);
        const actions = existing.children[1], nextActions = item.children[1];
        if (!actions?.isEqualNode(nextActions ?? null)) {
          actions?.remove();
          if (nextActions) existing.append(nextActions);
        }
        existing.version = item.version;
        items[index] = existing;
      }
    } else if (existing?.isEqualNode(item)) {
      items[index] = existing;
    }
  }
  const retained = new Set(items);
  for (const child of [...current.children]) if (!retained.has(child)) child.remove();
  items.forEach((child, i) => {
    if (current.children[i] !== child) current.insertBefore(child, current.children[i] ?? null);
  });
}

export async function renderInbox(context) {
  const ctx = { ...context, update };
  const { root, org, api, signal, params } = ctx;
  function panel(enabled) {
    if (!enabled) return null;
    const panel = el('div', 'stack');
    root.append(panel);
    return panel;
  }
  if (!org) root.append(el('p', 'empty', 'Select an available organization to review its inbox.'));
  const decisions = panel(org && api.has('roleTasks'));
  const roleTasks = decisions && roleTaskQueue(ctx);
  const stores = panel(org && api.has('memories'));
  const others = panel(api.info.mode === 'control' && api.has('roleTasks'));
  const durable = panel(org && api.has('inbox'));
  if (org && !decisions && !stores && !durable) root.append(el('p', 'empty', 'This host does not expose an inbox.'));
  const query = new URLSearchParams({ limit: 25 });
  if (params.has('cursor')) query.set('cursor', params.get('cursor'));
  let memories, revision = 0, roleTaskRevision = 0;

  async function update(events) {
    if (signal.aborted) return true;
    const all = events.some(e => e.eventType === 'resync');
    const local = events.filter(e => e.orgId == null || e.orgId === org?.id);
    const pending = decisions && (all || local.some(roleTaskChanged));
    const aggregate = others && (all || events.some(e => roleTaskChanged(e) && e.orgId !== org?.id));
    const queueDirty = durable && (all || local.some(queueChanged));
    const changes = stores ? memoryChanges(local) : [];
    const memoryChanged = stores && (all || changes.length);
    if (!pending && !aggregate && !queueDirty && !memoryChanged) return true;
    if (ctx.busy) {
      if (all || aggregate || queueDirty || memoryChanged) ctx.resync = true;
      else ctx.refreshRoleTasks = true;
      return true;
    }
    ctx.resync = false;
    if (pending) ctx.refreshRoleTasks = false;
    const version = all ? ++revision : revision;
    const roleTaskVersion = pending ? ++roleTaskRevision : roleTaskRevision;
    const tasks = [];
    function load(panel, title, read, render) {
      const outdated = () => signal.aborted || version !== revision || (panel === decisions && roleTaskVersion !== roleTaskRevision);
      function defer() {
        if (panel === decisions) ctx.refreshRoleTasks = true;
        else ctx.resync = true;
      }
      tasks.push(read().then(data => {
        if (outdated()) return;
        if (ctx.busy) defer();
        else reconcile(panel, render(data));
      }).catch(err => {
        if (outdated()) return;
        if (ctx.busy) defer();
        else {
          const warning = problem(`${title} unavailable: ${err.message}`);
          if (panel.children[0]?.className.includes('inbox-section')) {
            panel.children[1]?.remove();
            panel.append(warning);
          } else panel.replaceChildren(warning);
        }
      }));
    }
    let snapshot;
    const review = () => snapshot ??= api.snapshot(org.id, signal);
    const fullMemory = memoryChanged && (all || !memories || changes.some(change =>
      !Array.isArray(change?.staged) || !Object.hasOwn(memories, change.storeName ?? change.store)));
    if (pending) {
      const read = fullMemory ? review : () => readRoleTasks(ctx);
      load(decisions, 'Pending role tasks', read, roleTasks);
    }
    if (fullMemory) load(stores, 'Memory proposals', review, data => proposals(ctx, memories = data.memories));
    else if (memoryChanged) {
      for (const change of changes) memories[change.storeName ?? change.store].staged = change.staged;
      reconcile(stores, proposals(ctx, memories));
    }
    if (aggregate) load(others, 'Other organizations', () => api.get('/v1/role-tasks/pending', signal),
      data => otherOrganizations(ctx, data));
    if (queueDirty) load(durable, 'Durable inbox', () => api.get(api.path(org.id, `inbox?${query}`), signal),
      data => queue(ctx, data));
    await Promise.all(tasks);
    return true;
  }
  await update([{ eventType: 'resync' }]);
  return update;
}
