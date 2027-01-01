function segment(value) {
    if (typeof value !== 'string' || !value.trim() || value === '.' || value === '..' ||
        /[/\\\x00-\x1f\x7f]/.test(value)) {
        throw new TypeError('Invalid path segment');
    }
    return encodeURIComponent(value);
}

function checkPath(path) {
    if (typeof path !== 'string' || !path.startsWith('/') || /[#\\\x00-\x1f]/.test(path)) {
        throw new TypeError('Expected a same-origin absolute path');
    }
    for (const part of path.split('?', 1)[0].slice(1).split('/')) {
        segment(decodeURIComponent(part));
    }
    return path;
}

function controlId(id) {
    if (typeof id !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/.test(id)) {
        throw new TypeError('Invalid organization ID');
    }
    return id;
}

function organization(record, id = 'local') {
    return {
        id,
        name: record.orgName ?? record.org ?? id,
        version: record.orgVersion ?? record.version ?? null,
        status: record.status ?? null,
        generation: record.generation ?? null,
        lawSha256: record.lawSha256 ?? null,
        contractSha256: record.contractSha256 ?? null,
    };
}

async function authorize(method, path, signal) {
    if (!window.isSecureContext) throw new Error('Administrator changes require HTTPS or localhost.');
    const dialog = document.querySelector('#authorize');
    if (dialog.open) throw new Error('Finish the pending authorization first.');
    const input = dialog.querySelector('input');
    dialog.querySelector('code').textContent = `${method} ${path.split('?')[0]}`;
    dialog.returnValue = '';
    dialog.showModal();
    const cancel = () => dialog.close('cancel');
    signal?.addEventListener('abort', cancel, { once: true });
    try {
        await new Promise(resolve => dialog.addEventListener('close', resolve, { once: true }));
        if (dialog.returnValue !== 'authorize' || !input.value.trim()) throw new Error('Authorization cancelled.');
        return `Bearer ${input.value.trim()}`;
    } finally {
        input.value = '';
        signal?.removeEventListener('abort', cancel);
    }
}

// A desktop host answers consequential actions with the page where the owner confirms them with a passkey.
function openConsent(text) {
    let answer;
    try { answer = JSON.parse(text); } catch { return; }
    if (typeof answer?.consentUrl !== 'string') return;
    globalThis.location.assign(answer.consentUrl);
    throw new Error(answer.error ?? 'Confirm this on the approval page.');
}

// `transport` takes fetch's arguments and returns { ok, status, statusText, text() }.
export async function connect(signal, base = '', transport = (url, options) => fetch(url, options)) {
    if (typeof base !== 'string' || base.includes('?')) throw new TypeError('Invalid API prefix');
    const prefix = base.replace(/\/$/, '');
    if (prefix) checkPath(prefix);

    let explicitAdmin = false;
    async function request(method, path, body, signal) {
        signal?.throwIfAborted();
        const url = prefix + checkPath(path);
        const headers = {};
        if (method === 'POST') headers['Content-Type'] = 'application/json';
        if (explicitAdmin && method !== 'GET' && (path === '/mission/scale' ||
            /^\/v1\/(?:orgs\/[\w-]+\/)?sandboxes\/(?:lease|[^/]+\/[^/]+)(?:\/(?:snapshot|revoke-identity))?(?:\?.*)?$/.test(path) ||
            /^\/v1\/orgs\/[\w-]+(?:\?|\/(?:deploy|upgrade|pause|resume|memories\/[^/]+\/curate)$)/.test(path))) {
            headers.Authorization = await authorize(method, path, signal);
        }
        const response = await transport(url, {
            method, signal, mode: 'same-origin', redirect: 'error', cache: 'no-store',
            headers, body: method === 'POST' ? JSON.stringify(body) : undefined,
        });
        const text = await response.text();
        signal?.throwIfAborted();
        if (method !== 'GET') openConsent(text);
        if (!response.ok) {
            let detail = text;
            let diagnostics;
            try {
                const data = JSON.parse(text);
                detail = data.error ?? data.detail ?? data.title ?? text;
                if (Array.isArray(data.diagnostics)) diagnostics = data.diagnostics;
            } catch {
                // Proxies can return plain text instead of JSON.
            }
            throw Object.assign(new Error(`HTTP ${response.status}: ${detail || response.statusText}`),
                diagnostics ? { status: response.status, diagnostics } : { status: response.status });
        }
        return text ? JSON.parse(text) : null;
    }

    async function get(path, signal) {
        const first = await request('GET', path, undefined, signal);
        // Search and deadline sorting operate across the full inbox, including on older hosts.
        if (!path.endsWith('/role-tasks/pending') || !Array.isArray(first?.pending) ||
            !Number.isInteger(first.total) || first.pending.length >= first.total) return first;
        const pending = [...first.pending];
        while (pending.length < first.total) {
            const page = await request('GET', path + '?limit=500&offset=' + pending.length, undefined, signal);
            if (!Array.isArray(page?.pending)) throw new Error('Invalid role tasks response');
            if (!page.pending.length) break;
            pending.push(...page.pending);
        }
        return { ...first, pending };
    }
    let initialBootstrap;
    function post(path, body, signal) {
        initialBootstrap = undefined;
        return request('POST', path, body, signal);
    }
    const info = await get('/mission/discovery', signal);
    explicitAdmin = !prefix && info?.requiresAdminAuthorization === true;
    if (info?.protocolVersion !== 1 || !['visualizer', 'appliance', 'control', 'fleet'].includes(info.mode) ||
        !Array.isArray(info.capabilities) || !info.capabilities.every(cap => typeof cap === 'string')) {
        throw new Error('Unsupported mission discovery response');
    }
    const control = info.mode === 'control';
    const visualizer = info.mode === 'visualizer';
    const has = cap => info.capabilities.includes(cap);
    function requireCapability(cap) {
        if (!has(cap)) throw new Error(`Unsupported capability: ${cap}`);
    }

    function path(orgId, suffix) {
        const root = control ? `/v1/orgs/${controlId(orgId)}` : '/v1';
        if (typeof suffix !== 'string') throw new TypeError('Invalid API suffix');
        return root + checkPath(suffix.startsWith('/') ? suffix : '/' + suffix);
    }

    async function health(signal) {
        requireCapability('health');
        return get('/healthz', signal);
    }

    async function ring(signal) {
        requireCapability('ring');
        return get('/ring', signal);
    }

    async function orgs(signal) {
        signal?.throwIfAborted();
        if (control) {
            requireCapability('orgs');
            const result = await get('/v1/orgs', signal);
            return result.orgs.map(record => organization(record, controlId(record.orgId)));
        }
        if (has('health')) return [organization(await health(signal))];
        if (has('bootstrap')) {
            const data = await get('/api/bootstrap', signal);
            const { topology, bundle } = data;
            // A visualizer refresh discovers its single org from the full snapshot.
            if (signal) initialBootstrap = { signal, data };
            return [organization({ ...topology, ...bundle })];
        }
        return [organization({})];
    }

    async function snapshot(orgId, signal) {
        signal?.throwIfAborted();
        if (control) controlId(orgId);
        const data = { topology: null, actorStates: {}, flights: [], pendingRoleTasks: [], memories: {}, bundle: {} };
        if (control && has('topology')) {
            Object.assign(data, await get(`/api/orgs/${orgId}/topology`, signal));
        } else if (!control && has('bootstrap')) {
            const initial = initialBootstrap;
            initialBootstrap = undefined;
            Object.assign(data, initial && initial.signal === signal ? initial.data : await get('/api/bootstrap', signal));
        } else {
            if (has('state')) data.actorStates = await get(path(orgId, 'state'), signal);
            if (has('flights')) data.flights = await get(path(orgId, 'flights'), signal);
        }
        // Embedded snapshots only include the interactive broker, not deferred or webhook tasks.
        if (!visualizer && has('roleTasks')) {
            const result = await get(path(orgId, 'role-tasks/pending'), signal);
            if (!Array.isArray(result?.pending)) throw new Error('Invalid role tasks response');
            data.pendingRoleTasks = result.pending;
            data.roleTaskMode = result.mode;
            if (result.interactive !== undefined) data.interactiveRoleTasks = result.interactive;
        }
        if (control && has('memories')) {
            const stores = (data.topology?.nodes ?? []).filter(node => node.kind === 'memory');
            data.memories = Object.fromEntries(await Promise.all(stores.map(async ({ id, metadata }) => {
                const store = await get(path(orgId, `memories/${segment(id)}`), signal);
                return [id, { ...metadata, ...store }];
            })));
        }
        return data;
    }

    async function respondRoleTask(orgId, taskId, response, signal) {
        requireCapability('roleTasks');
        if (!response || typeof response !== 'object' || Array.isArray(response))
            throw new TypeError('Expected a role task response object');
        const id = segment(taskId);
        const url = visualizer ? `/api/role-tasks/${id}/respond` : path(orgId, `role-tasks/${id}/respond`);
        return post(url, { response }, signal);
    }

    async function curate(orgId, name, index, action, expectedProposal, signal) {
        requireCapability('memories');
        if (!['promote', 'discard'].includes(action)) throw new TypeError('Invalid curation action');
        // An omitted or non-Int32 index can apply the action to every proposal.
        if (!Number.isInteger(index) || index < 0 || index > 2147483647) throw new TypeError('Invalid proposal index');
        if (typeof expectedProposal?.proposedBy !== 'string' || expectedProposal.entry === undefined)
            throw new TypeError('Missing reviewed proposal');
        const store = segment(name);
        const url = visualizer ? `/api/memory/${store}/curate` : path(orgId, `memories/${store}/curate`);
        return post(url, { index, action, expectedProposal }, signal);
    }

    function queryUrl(orgId, resource, params) {
        const base = visualizer ? `/api/${resource}` : path(orgId, resource);
        if (!params) return base;
        const qs = new URLSearchParams();
        for (const [k, v] of Object.entries(params)) {
            if (v != null && v !== '') qs.set(k, String(v));
        }
        const suffix = qs.toString();
        return suffix ? `${base}?${suffix}` : base;
    }

    async function telemetry(orgId, signal) {
        requireCapability('telemetry');
        return get(queryUrl(orgId, 'telemetry'), signal);
    }

    async function correlations(orgId, params, signal) {
        requireCapability('correlations');
        return get(queryUrl(orgId, 'correlations', params), signal);
    }

    async function queryFlights(orgId, params, signal) {
        requireCapability('flights');
        return get(queryUrl(orgId, 'flights', params), signal);
    }

    async function stateKeys(orgId, actor, params, signal) {
        requireCapability('stateKeys');
        return get(queryUrl(orgId, `state/${segment(actor)}/keys`, params), signal);
    }

    // Served by the embedded host (visualizer and appliance UI) for its single org; control planes do not offer it.
    function counterfactualUrl() {
        requireCapability('counterfactual');
        if (control) throw new Error('Unsupported capability: counterfactual');
        return '/api/counterfactual';
    }

    async function counterfactualInfo(orgId, signal) {
        return get(counterfactualUrl(), signal);
    }

    async function counterfactual(orgId, body, signal) {
        if (!body || typeof body !== 'object' || Array.isArray(body)) throw new TypeError('Expected a comparison request object');
        return post(counterfactualUrl(), body, signal);
    }

    function remove(path, signal) {
        initialBootstrap = undefined;
        return request('DELETE', path, undefined, signal);
    }

    function listSandboxes(orgId, filters = {}, signal) {
        const qs = new URLSearchParams();
        for (const [k, v] of Object.entries(filters)) if (v) qs.set(k, v);
        const suffix = qs.size ? `/sandboxes?${qs}` : '/sandboxes';
        return get(path(orgId, suffix), signal);
    }

    function sandboxLeaseSuffix(agent, threadKey, action = '', extraParams = {}) {
        const safePathSeg = v => typeof v === 'string' && v.trim() && v !== '.' && v !== '..' && !/[/\\\x00-\x1f\x7f]/.test(v);
        const isReservedAgent = typeof agent === 'string' && agent.trim().toLowerCase() === 'lease';
        const qs = new URLSearchParams();
        if (!isReservedAgent && safePathSeg(agent) && safePathSeg(threadKey)) {
            for (const [k, v] of Object.entries(extraParams)) if (v != null && v !== '') qs.set(k, String(v));
            const base = `/sandboxes/${segment(agent)}/${segment(threadKey)}${action ? '/' + action : ''}`;
            return qs.size ? `${base}?${qs}` : base;
        }
        qs.set('agent', String(agent ?? ''));
        qs.set('thread', String(threadKey ?? ''));
        for (const [k, v] of Object.entries(extraParams)) if (v != null && v !== '') qs.set(k, String(v));
        return `/sandboxes/lease${action ? '/' + action : ''}?${qs}`;
    }

    function getSandbox(orgId, agent, threadKey, signal) {
        return get(path(orgId, sandboxLeaseSuffix(agent, threadKey)), signal);
    }

    function listSandboxFiles(orgId, agent, threadKey, relPath = '.', signal) {
        return get(path(orgId, sandboxLeaseSuffix(agent, threadKey, 'files', { path: relPath || '.' })), signal);
    }

    function sandboxFileUrl(orgId, agent, threadKey, relPath, download = false) {
        return prefix + path(orgId, sandboxLeaseSuffix(agent, threadKey, 'files', { path: relPath, [download ? 'download' : 'read']: '1' }));
    }

    async function readSandboxFileText(orgId, agent, threadKey, relPath, signal) {
        signal?.throwIfAborted();
        const response = await transport(sandboxFileUrl(orgId, agent, threadKey, relPath, false), {
            method: 'GET', signal, mode: 'same-origin', redirect: 'error', cache: 'no-store',
        });
        const text = await response.text();
        if (!response.ok) throw new Error(`HTTP ${response.status}: ${text || response.statusText}`);
        return text;
    }

    function snapshotSandbox(orgId, agent, threadKey, signal) {
        return post(path(orgId, sandboxLeaseSuffix(agent, threadKey, 'snapshot')), {}, signal);
    }

    function revokeSandboxIdentity(orgId, agent, threadKey, signal) {
        return post(path(orgId, sandboxLeaseSuffix(agent, threadKey, 'revoke-identity')), {}, signal);
    }

    function destroySandbox(orgId, agent, threadKey, purge = false, signal) {
        return remove(path(orgId, sandboxLeaseSuffix(agent, threadKey, '', purge ? { purge: 'true' } : {})), signal);
    }

    return {
        base: prefix, info, has, orgs, snapshot, health, ring, get, post, remove, path, respondRoleTask, curate,
        telemetry, correlations, queryFlights, stateKeys, counterfactualInfo, counterfactual,
        listSandboxes, getSandbox, listSandboxFiles, sandboxFileUrl, readSandboxFileText,
        snapshotSandbox, revokeSandboxIdentity, destroySandbox,
    };
}
