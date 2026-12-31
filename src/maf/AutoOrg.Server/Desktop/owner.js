const main = document.getElementById('main');

// Text here comes from an AI app. Characters that hide or reorder text are shown as what they are.
const hidden = /(?![\n\t ])[\p{Cc}\p{Cf}\p{Co}\p{Cn}\p{Cs}\p{Z}\p{Default_Ignorable_Code_Point}\u2800]/gu;
// A Windows line ending is one everybody reads the same way.
const visible = text => String(text).replace(/\r\n/g, '\n').replace(hidden, c => `[U+${c.codePointAt(0).toString(16).toUpperCase().padStart(4, '0')}]`);

function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key === 'class') node.className = value;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (key in node) node[key] = value;
    else node.setAttribute(key, value);
  }
  node.append(...children.flat().filter(child => child != null).map(child => child instanceof Node ? child : visible(child)));
  return node;
}

function show(title, ...content) {
  document.title = visible(title);
  const heading = el('h1', { tabIndex: -1 }, title);
  main.replaceChildren(heading, ...content.flat().filter(Boolean));
  heading.focus({ preventScroll: true });
}

async function api(path, body) {
  const response = await fetch(`/owner/api/${path}`, {
    method: body ? 'POST' : 'GET', cache: 'no-store',
    headers: body ? { 'Content-Type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined,
  });
  const data = await response.json().catch(() => ({}));
  if (data.signIn) {
    // Only a server that people sign in to says this. Come back here afterwards.
    const to = new URL(data.signIn, location.origin);
    if (!to.searchParams.has('next')) to.searchParams.set('next', location.pathname + location.search);
    location.assign(to);
    return new Promise(() => {});
  }
  if (!response.ok) throw Object.assign(new Error(data.error ?? `Request failed (${response.status}).`), { code: data.code, status: response.status });
  return data;
}

const decode = text => Uint8Array.from(atob(text.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0));
const encode = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
const descriptor = item => ({ ...item, id: decode(item.id), transports: item.transports ?? undefined });

async function createPasskey(options) {
  const credential = await navigator.credentials.create({ publicKey: {
    ...options, challenge: decode(options.challenge), user: { ...options.user, id: decode(options.user.id) },
    excludeCredentials: (options.excludeCredentials ?? []).map(descriptor), extensions: undefined,
  } });
  return {
    id: credential.id, rawId: encode(credential.rawId), type: credential.type, clientExtensionResults: {},
    response: {
      attestationObject: encode(credential.response.attestationObject),
      clientDataJSON: encode(credential.response.clientDataJSON),
      transports: credential.response.getTransports?.() ?? [],
    },
  };
}

async function sign(options) {
  const credential = await navigator.credentials.get({ publicKey: {
    ...options, challenge: decode(options.challenge), allowCredentials: options.allowCredentials.map(descriptor), extensions: undefined,
  } });
  const { authenticatorData, clientDataJSON, signature, userHandle } = credential.response;
  return {
    id: credential.id, rawId: encode(credential.rawId), type: credential.type, clientExtensionResults: {},
    response: {
      authenticatorData: encode(authenticatorData), clientDataJSON: encode(clientDataJSON), signature: encode(signature),
      userHandle: userHandle ? encode(userHandle) : null,
    },
  };
}

/** Runs `work` for a button: one at a time, with the failure shown next to it. */
function action(label, work, className = '') {
  const button = el('button', { type: 'button', class: className, async onclick() {
    const row = button.parentElement;
    row.nextElementSibling?.classList.contains('error') && row.nextElementSibling.remove();
    const buttons = [...row.querySelectorAll('button')];
    for (const item of buttons) item.disabled = true;
    try { await work(); }
    catch (error) {
      const text = error.name === 'NotAllowedError' ? 'Not approved. Your passkey was not used.' : error.message;
      if (row.isConnected) row.after(el('p', { class: 'error', role: 'alert' }, text));
    }
    finally { for (const item of buttons) item.disabled = false; }
  } }, label);
  return button;
}

async function approve(request) {
  const { ceremonyId, publicKey } = await api('challenge', request);
  return api('complete', { ceremonyId, credential: await sign(publicKey) });
}

const manage = owner => [el('p', {}, el('a', { href: '/mission/#map' }, 'Your organizations on the map')),
  el('p', {}, el('a', { href: '/owner/connections' }, 'AI model, tools and spending limits')),
  el('p', {}, el('a', { href: '/owner/delayed' }, 'Delayed and stopped work')),
  owner.signedInAs ? el('p', { class: 'muted' }, `Signed in as ${owner.signedInAs}. `, el('a', { href: '/owner/history' }, 'What happened here'), ' · ',
    el('a', { href: '/owner/setup' }, 'Passkeys')) : null];
const back = () => el('p', {}, el('a', { href: '/owner/approvals' }, 'See everything waiting for you'));
const words = name => name.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/_/g, ' ');
const sentence = name => { const text = words(name).toLowerCase(); return text[0].toUpperCase() + text.slice(1); };
const when = time => new Date(time).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' });
const value = item => item == null ? '—' : typeof item === 'boolean' ? (item ? 'Yes' : 'No')
  : typeof item === 'object' ? JSON.stringify(item) : String(item);

const severity = { danger: 0, warning: 1, info: 2 };
function points(items) {
  return el('ul', { class: 'points' }, [...items].sort((a, b) => severity[a.level] - severity[b.level]).map(item =>
    el('li', { class: item.level }, item.long
      ? el('details', {}, el('summary', {}, item.text), el('pre', {}, item.detail))
      : [item.text, item.detail ? el('pre', {}, item.detail) : null])));
}

function needsSetup() {
  show('Set up your approval passkey',
    el('p', {}, 'Your AI app can build and run organizations, but it can’t approve anything for you. Approvals use your fingerprint, face or computer PIN.'),
    el('p', { class: 'muted' }, 'You do this once. A setup page opens in your browser.'),
    el('div', { class: 'actions' }, action('Set up passkey', async () => {
      const { ok, error, url } = await api('setup/start', {});
      if (!ok) throw new Error(error);
      if (url) return location.assign(url);
      show('Finish in the setup page', el('p', {}, 'When you’re done there, come back and reload this page.'),
        el('div', { class: 'actions' }, action('Reload', () => location.reload(), 'primary')));
    }, 'primary')));
}

async function setup() {
  const code = location.hash.slice(1);
  history.replaceState(null, '', location.pathname);
  // Without a code this is a server people sign in to, where one passkey can let in another.
  const owner = code ? {} : (await api('items')).owner;
  const create = async () => {
    const { publicKey } = await api('setup/options', { code });
    await api('setup/complete', { code, credential: await createPasskey(publicKey) });
    show('Passkey ready', el('p', {}, 'You can close this page and go back to the approval.'), owner.signedInAs ? back() : null);
  };
  if (owner.enrolled) {
    const change = kind => async () => { await approve({ action: { method: 'POST', path: '/owner/api/setup/change', body: { kind } } }); await create(); };
    return show('Your approval passkeys', el('p', {}, 'Your current passkey has to agree to a new one. Lost it? Ask whoever runs this server to reset it.'),
      el('div', { class: 'actions' }, action('Add a passkey', change('add'), 'primary'), action('Replace all with a new one', change('replace')),
        action('Sign out', async () => { await fetch('/owner/logout', { method: 'POST' }); location.assign('/owner/approvals'); })), back());
  }
  show('Set up your approval passkey',
    el('p', {}, 'This lets you, and only you, approve what your AI app’s organizations do.'),
    el('div', { class: 'actions' }, action('Create passkey', create, 'primary')));
}

const happened = {
  signed_in: 'Signed in', approved: 'Approved', carried_out: 'Carried out', declined: 'Declined', passkey_enrolled: 'Set up a passkey', passkey_reset: 'Passkeys were reset',
  deploy: 'Created or changed', upgrade: 'Changed', mode: 'Asked to go live or back to draft', respond: 'Answered a decision', work: 'Sent work', inspect: 'Looked at a tool',
};

async function past() {
  const { entries } = await api('history');
  show('What happened here', el('p', { class: 'muted' }, 'The newest first. Nobody can change this list.'),
    entries.map(entry => el('div', { class: 'card' }, el('strong', {}, happened[entry.action] ?? sentence(entry.action)),
      [entry.org, entry.what, entry.result].filter(Boolean).length ? el('p', {}, [entry.org, entry.what, entry.result].filter(Boolean).join(' · ')) : null,
      el('span', { class: 'muted' }, `${when(entry.at)} · ${entry.name ?? ''} · ${entry.through ?? ''}`))), back());
}

async function list() {
  const { owner, proposals, tasks } = await api('items');
  if (!proposals.length && !tasks.length) {
    show('Nothing is waiting for you', el('p', { class: 'muted' }, 'When an organization needs your decision, it appears here.'),
      owner.enrolled ? null : el('p', {}, 'You haven’t set up a passkey yet. You’ll be asked to when you first approve something.'), manage(owner));
    return;
  }
  show('Waiting for you',
    tasks.length ? el('h2', {}, 'Decisions') : null,
    tasks.map(task => el('a', { class: 'card', href: task.url }, el('strong', {}, sentence(task.taskName)),
      el('span', { class: 'muted' }, `${words(task.orgName)}${task.draft ? ' (draft)' : ''} · asks ${words(task.roleName)} · ${when(task.requestedAt)}`))),
    proposals.length ? el('h2', {}, 'Changes your AI app wants to make') : null,
    proposals.map(item => el('a', { class: 'card', href: item.url }, el('strong', {}, item.title),
      el('span', { class: 'muted' }, when(item.createdAt)))), manage(owner));
}

async function proposal(id) {
  const [item, { owner }] = await Promise.all([api(`proposals/${encodeURIComponent(id)}`), api('items')]);
  if (item.status !== 'pending') {
    const text = { applied: 'You approved this and it’s done.', declined: 'This was declined.', superseded: 'A newer request replaced this one.',
      applying: 'You approved this and it’s being carried out.',
      stale: 'The organization changed after this was requested, so it no longer applies.', failed: 'This was approved but could not be carried out.' };
    show(item.title, el('p', {}, text[item.status] ?? item.status), back());
    return;
  }
  if (!owner.enrolled) return needsSetup();
  // A change that breaks something shouldn't make agreeing the easy choice.
  const risky = item.kind === 'change' && item.points.some(point => point.level === 'danger');
  const yes = action('Approve', async () => { await approve({ proposalId: item.id }); show('Done', el('p', {}, `${item.title}: approved.`), back()); }, risky ? '' : 'primary');
  const no = action('Decline', async () => { await api('decline', { proposalId: item.id }); show('Declined', el('p', {}, 'Nothing was changed.'), back()); }, risky ? 'primary' : '');
  show(item.title, el('p', { class: 'muted' }, `Requested ${when(item.createdAt)}. Nothing has changed yet.`), points(item.points),
    el('div', { class: 'actions' }, risky ? [no, yes] : [yes, no]));
}

function control(field) {
  const type = field.type.replace(/\?$/, '');
  const label = sentence(field.name);
  if (field.options?.length)
    return { field, node: el('label', {}, label, el('select', { name: field.name }, field.options.map(option => el('option', { value: option }, words(option))))) };
  if (type === 'Bool')
    return { field, node: el('label', {}, label, el('select', { name: field.name }, el('option', { value: 'true' }, 'Yes'), el('option', { value: 'false' }, 'No'))) };
  const numeric = type === 'Int' || type === 'Float';
  const odd = visible(field.defaultValue ?? '') !== String(field.defaultValue ?? '');
  return { field, node: el('label', {}, label, odd ? el('small', {}, `Suggested: ${field.defaultValue}`) : null, el('input', {
    name: field.name, type: numeric ? 'number' : 'text', step: type === 'Float' ? 'any' : undefined, required: !field.optional,
    value: field.defaultValue ?? '' })) };
}

function read({ field, node }) {
  const input = node.querySelector('input, select');
  if (!input.reportValidity()) throw new Error(`Fill in ${words(field.name).toLowerCase()}.`);
  if (input.value === '' && field.optional) return undefined;
  const type = field.type.replace(/\?$/, '');
  return type === 'Bool' ? input.value === 'true' : type === 'Int' || type === 'Float' ? Number(input.value) : input.value;
}

async function task(orgId, taskId) {
  const { owner, tasks } = await api('items');
  const item = tasks.find(entry => entry.orgId === orgId && entry.taskId === taskId);
  if (!item) return show('Already answered', el('p', {}, 'This request was answered or expired.'), back());
  if (!owner.enrolled) return needsSetup();
  const fields = item.schema?.responseFields ?? [];
  // A single yes/no answer becomes two buttons; anything else becomes a form.
  const yesNo = fields.length === 1 && fields[0].type.replace(/\?$/, '') === 'Bool' ? fields[0].name : null;
  const controls = yesNo ? [] : fields.map(control);
  const respond = response => async () => {
    await approve({ orgId, taskId, response: typeof response === 'function' ? response() : response });
    show('Done', el('p', {}, 'Your decision was recorded.'), back());
  };
  show(item.schema?.prompt || sentence(item.taskName),
    item.draft ? el('span', { class: 'tag' }, 'Draft: nothing real happens') : null,
    el('p', { class: 'muted' }, `${words(item.orgName)} asks ${words(item.roleName)}. Requested ${when(item.requestedAt)}.${item.expiresAt ? ` Expires ${when(item.expiresAt)}.` : ''}`),
    el('div', { class: 'card' }, el('dl', {}, Object.entries(item.contextArgs ?? {}).flatMap(([key, entry]) => [el('dt', {}, sentence(key)), el('dd', {}, value(entry))]))),
    controls.map(entry => entry.node),
    el('div', { class: 'actions' }, yesNo
      ? [action('Approve', respond({ [yesNo]: true }), 'primary'), action('Reject', respond({ [yesNo]: false }))]
      : action('Submit', respond(() => Object.fromEntries(controls.map(entry => [entry.field.name, read(entry)]).filter(([, v]) => v !== undefined))), 'primary')));
}

const [, , page, first, second] = location.pathname.split('/').map(decodeURIComponent);
try {
  if (page === 'setup') await setup();
  else if (page === 'history') await past();
  else if (page === 'proposals') await proposal(first);
  else if (page === 'tasks') await task(first, second);
  else if (page === 'connections') await (await import('/owner/connections.js')).connections({ el, show, action, api, approve, when, needsSetup });
  else if (page === 'delayed') await (await import('/owner/delayed.js')).delayed({ el, show, action, api, approve, when, sentence, words, needsSetup, back });
  else await list();
} catch (error) {
  show(error.status === 401 ? 'Open this from your AI app' : 'Something went wrong',
    el('p', {}, error.status === 401 ? 'Use the link in your AI app, or run “aorg-server open” on this computer.' : error.message));
}
