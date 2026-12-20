import { icon, mark, vendors } from './icons.js';
import { activity, approval, btn, day, empty, esc, flight, heading, latest, link, num, pill, releaseFor, stats, status, table, time, traffic, usd } from './components.js';

function helpdesk(s) {
  const cases = latest(Object.values(s.tickets));
  const closed = cases.filter(t => t.closed).length;
  return `${stats([
    ['Open cases', cases.length - closed, `${closed} closed`, 'helpdesk'],
    ['Demand signals', num(Object.values(s.backlog).reduce((n, v) => n + v, 0)), 'Unshipped capabilities', 'people'],
    ['Bug reports', cases.filter(t => t.kind === 'Bug').length, 'Grouped by incident', 'signal', '#ff867d'],
    ['Billing requests', cases.filter(t => t.kind === 'Refund').length, 'Linked to paid invoices', 'payflow', '#a196ff'],
  ])}
  <section class="card">${heading('Customer conversations', btn('request', 'New request', 'plus', 'primary'))}
    ${cases.length ? cases.map(t => {
      const release = releaseFor(s, t);
      return `<article class="case"><div class="lineup">${status(release ? 'Shipped' : t.status)}
        <small>${esc(t.kind)} / ${day(t.day)}</small>${flight(s, t.id)}</div><h3>${esc(t.subject)}</h3>
        <p>${esc(t.message)}</p>
        ${release ? `<p class="response">${icon('check', 15)}${esc(release.product)} ${link('product', 'Open customer app', 'arrow', 'quiet')}</p>
          ${release.marketing ? `<p>${esc(release.marketing)} ${link('adsphere', 'See campaign', 'adsphere', 'quiet')}</p>` : ''}`
        : t.resolution ? `<p>${esc(t.resolution)}</p>` : ''}</article>`;
    }).join('')
    : empty('No tickets yet', 'Make a request as a customer, or advance the market to collect incoming cases.',
      btn('feature:csv', 'Request CSV export', 'plus'), 'helpdesk')}</section>`;
}

function forge(s) {
  const groups = new Map();
  for (const b of latest(s.builds)) {
    if (!groups.has(b.ticket)) groups.set(b.ticket, []);
    groups.get(b.ticket).push(b);
  }
  return `<div class="pair">
    <section class="card">${heading('pulsemetrics / product', pill(`${groups.size} pull requests`), 'forge')}
    ${groups.size ? [...groups.values()].map(revs => {
      const head = revs[0];
      return `<article class="case">${heading(`#${head.pr}  ${s.tickets[head.ticket].subject}`, flight(s, head.ticket))}
        <div class="lineup"><code>${esc(head.branch)}</code>${icon('arrow', 15)}<code>main</code>
        ${status(head.status === 'Live' ? 'Merged' : head.status)}</div>
        ${revs.map(b => `<div class="commit">${icon('forge', 16)}<div><b>${esc(b.summary)}</b>
          <p>Revision ${b.revision} / <code>${esc(b.hash)}</code></p></div>${status(b.status)}</div>`).join('')}
      </article>`;
    }).join('') : empty('No pull requests', 'An engineer opens a branch after Support routes the first request.',
      link('helpdesk', 'Open Helpdesk', 'helpdesk'), 'forge')}</section>
    <section class="card">${heading('Product roadmap', '', 'layers')}
      ${Object.entries(s.catalog).map(([code, name]) => `<div class="case">${heading(name, s.features.includes(code) ? status('Live') :
        pill(`${s.backlog[code]} requests`))}<small>${esc(code)} / ${s.features.includes(code) ? 'Released' : 'Development queue'}</small></div>`).join('')}
      <p class="muted">The simulated workspace assigns each revision a content hash. Only the reviewed build can reach production.</p>
    </section></div>`;
}

function buildcloud(s) {
  const rows = latest(s.builds);
  return `${stats([
    ['Production', `v1.${s.version}`, `${s.releases.length} releases this run`, 'rocket'],
    ['Builds', rows.length, `${rows.filter(b => b.status === 'Failed').length} failed CI`, 'buildcloud', '#729fff'],
    ['TechLead queue', s.gates.filter(g => g.roleName === 'TechLead').length, 'Hash-pinned decisions', 'shield', '#ffc469'],
    ['Canary', s.fail_next ? 'Fault armed' : 'Ready', 'Next deployment', 'signal'],
  ])}
  ${s.gates.filter(g => g.roleName === 'TechLead').map(g => approval(s, g)).join('')}
  <section class="card">${heading('Build pipelines', btn('rollback', s.fail_next ? 'Disarm rollback' : 'Fail next canary', 'refresh'))}
    ${rows.length ? rows.map(b => `<article class="case">${heading(`${s.tickets[b.ticket].subject} / r${b.revision}`, flight(s, b.ticket))}
      <div class="lineup">${status(b.status)}<code>${esc(b.hash)}</code><small>PR #${esc(b.pr)}</small></div>
      <div class="tests">${b.tests.map(t => `<span class="${t.ok ? 'ok' : 'negative'}">${icon(t.ok ? 'check' : 'close', 15)}${esc(t.name)}</span>`).join('')}</div>
      <p>${esc(b.feedback)}</p></article>`).join('') :
    empty('Waiting for a candidate', 'BuildCloud runs isolated tests before requesting TechLead approval.',
      link('forge', 'See roadmap', 'forge'), 'buildcloud')}</section>`;
}

function signal(s) {
  const active = s.incidents.filter(i => i.resolved === null);
  const errors = s.incidents.reduce((n, i) => n + i.failures, 0);
  return `${stats([
    ['Production', `v1.${s.version}`, 'PulseMetrics', 'rocket'],
    ['Open incidents', active.length, `${s.incidents.length - active.length} resolved`, 'signal', '#ff867d'],
    ['Failures', num(errors), 'Including customer reports', 'warning', '#ff867d'],
    ['Churn', s.churn, 'Subscriptions lost', 'people'],
  ])}
  <div class="pair">${traffic(s, true)}<section class="card">${heading('Incident response', btn('incident:api', 'Report 503', 'bolt'))}
    ${s.incidents.length ? latest(s.incidents).map(i => `<article class="case"><div class="lineup">
      ${status(i.resolved === null ? 'Incident' : 'Resolved')}${flight(s, i.ticket)}</div><h3>${esc(i.issue)}</h3>
      <p>${num(i.failures)} failures &middot; ${day(i.since)} to ${i.resolved === null ? 'now' : day(i.resolved)}</p></article>`).join('')
    : empty('All systems healthy', 'A production fault creates a real Helpdesk case. Repeated errors attach to the same incident.', '', 'signal')}</section></div>`;
}

function adsphere(s) {
  const sum = field => s.campaigns.reduce((n, c) => n + c[field], 0);
  return `${stats([
    ['Prepaid media', usd(s.metrics.spend), `${usd(sum('remaining'))} left to deliver`, 'adsphere', '#ffc469'],
    ['Impressions', num(sum('impressions')), 'Simulated search inventory', 'market'],
    ['Paid clicks', num(sum('clicks')), 'Included in site traffic', 'pulse'],
    ['New customers', num(sum('conversions')), s.metrics.cac === null ? 'No paid signups' : `${usd(s.metrics.cac)} per customer`, 'people'],
  ])}
  <section class="card">${heading('Search campaigns', btn('step', 'Deliver next day', 'calendar'))}
    ${s.campaigns.length ? latest(s.campaigns).map(c => `<article class="advert">
      <div class="creative"><small>Sponsored &middot; pulsemetrics.example</small><h3>${esc(c.headline)}</h3>
        <p>Product analytics for teams. Explore the latest release in your workspace.</p>${link('product', 'View landing page', 'exit', 'quiet')}</div>
      <div>${heading(`${c.id} / ${usd(c.budget)}`, status(c.remaining ? 'Live' : 'Delivered'))}
        <progress max="${c.budget}" value="${c.budget - c.remaining}"></progress>
        <p>${usd(c.budget - c.remaining)} delivered &middot; ${num(c.clicks)} clicks &middot; ${num(c.conversions)} conversions</p>
        <p>${usd(c.revenue)} in first payments &middot; ${(c.revenue / c.budget).toFixed(2)}x prepaid spend</p>
        ${flight(s, c.ticket)}</div></article>`).join('') :
    empty('No spend before release', 'Marketing needs a confirmed feature, screened copy and an approved budget.',
      link('buildcloud', 'View builds', 'buildcloud'), 'adsphere')}</section>`;
}

function payflow(s) {
  const settled = s.refunds.filter(r => r.status === 'Settled');
  return `${stats([
    ['Subscriptions', num(s.metrics.customers), `${usd(s.metrics.mrr)} monthly`, 'people'],
    ['Payments', usd(s.metrics.revenue), 'Excludes imported invoices', 'payflow', '#a196ff'],
    ['Refunds', usd(settled.reduce((n, r) => n + r.amount, 0)), `${settled.length} settled`, 'refresh'],
    ['Failures', num(s.failed_charges), s.outage ? `Outage: ${s.outage}d remaining` : 'Network healthy', 'signal', '#ff867d'],
  ])}
  <section class="card">${heading('Refunds', btn('refund:250', 'Request $250 refund', 'plus'))}
    ${s.refunds.length ? table(['Invoice', 'Amount', 'Status', 'Ticket'], latest(s.refunds).map(r =>
      [esc(r.invoice), usd(r.amount), status(r.status), flight(s, r.ticket)])) :
    '<p>Refunds over $100 require a Founder decision. Pending requests are not settlements.</p>'}</section>
  <section class="card">${heading('Subscriptions', btn('enterprise', 'Add enterprise signup', 'plus'))}
    ${table(['Account', 'Plan', 'Monthly', 'Source', 'Next renewal'], latest(s.customers).slice(0, 8).map(c =>
      [esc(c.name), c.plan, usd(c.price), esc(c.source), c.active ? day(c.renew) : pill('Cancelled')]))}</section>
  <section class="card">${heading('Recent invoices')}
    ${table(['Invoice', 'Account', 'Day', 'Source', 'Amount', 'Payment'], latest(s.invoices).map(i =>
      [esc(i.id), esc(i.customer), i.day, esc(i.source), usd(i.amount), status(i.status)]))}</section>`;
}

export function plans(s) {
  return `<section class="card">${heading('Operating reviews', btn('review', 'Run review', 'refresh'))}
    ${s.plans.length ? latest(s.plans).slice(0, 5).map(p => `<article class="case">${heading(`${day(p.day)} / ${s.catalog[p.priority] || 'Retention'}`, flight(s, p.ticket))}
      <p>${esc(p.rationale)}</p>${pill(usd(p.budget) + ' weekly ceiling', 'good')}</article>`).join('') :
    '<p>Every seventh day, Operations reviews paid acquisition costs, protects cash reserves and prioritizes customer requests. Run an early review to see the plan.</p>'}</section>`;
}

function ledgerly(s) {
  const net = s.cash - s.opening;
  return `${stats([
    ['Available cash', usd(s.cash), `${usd(s.opening)} opening balance`, 'wallet'],
    ['Net cash flow', usd(net), 'After refunds and prepaid ads', 'market', net < 0 ? '#ff867d' : 'var(--green)'],
    ['Operating costs', usd(s.expenses), `${usd(s.config.expenses)} per day`, 'ledgerly'],
    ['Acquisition room', usd(Math.max(0, s.budget - s.committed)), `${usd(s.budget)} weekly ceiling`, 'adsphere', '#ffc469'],
  ])}
  ${plans(s)}
  <section class="card">${heading('General ledger', pill('USD'))}
    ${table(['Day', 'Category', 'Reference', 'Movement', 'Balance'], latest(s.ledger).map(r => [r.day, esc(r.kind),
      esc(r.detail) + ' ' + (r.ticket ? flight(s, r.ticket) : ''), `<span class="${r.amount < 0 ? 'negative' : 'ok'}">${usd(r.amount)}</span>`, usd(r.balance)]))}</section>`;
}

export function vendorView(s, id) {
  const [name, color, category] = vendors[id];
  return `<div class="vendor" style="--brand:${color}">
    <div class="page-title"><div class="identity">${mark(id, 26)}<div><h1>${name}</h1><p>${category} / PulseMetrics</p></div></div>
    ${btn('calls:' + id, `API calls (${s.counts[id] || 0})`, 'calls')}</div>
    ${{ helpdesk, forge, buildcloud, signal, adsphere, payflow, ledgerly }[id](s)}
    ${activity(s, id, 4)}
    </div>`;
}

export function callList(s, rows, vendor, before) {
  return `<div class="tabs">${['', ...Object.keys(vendors)].map(id =>
    btn('calls:' + id, vendors[id]?.[0] ?? 'All', '', vendor === id ? 'selected' : '')).join('')}</div>
    ${rows.length ? `<div class="requests">${rows.map(c => `<button data-do="detail:${c.id}">
      ${mark(c.vendor)}<span><b>${esc(c.op)}</b><small>${esc(c.caller)} &middot; ${esc(c.ticket)} ${c.replay ? '/ replay' : ''}</small></span>
      <small>${time(c.at)}<br>${c.duration_ms} ms</small>${pill(c.status, c.status === 200 ? 'good' : 'bad')}${icon('next', 14)}</button>`).join('')}</div>`
    : empty('No API calls yet', 'This is the vendor request log, not the organization flight log. Only received HTTP requests appear here.', '', 'calls')}
    <div class="actions">${before ? btn(`calls:${vendor}`, 'Latest', 'back') : ''}
    ${rows.length === 50 ? btn(`calls:${vendor}:${rows.at(-1).id}`, 'Older calls', 'arrow') : ''}</div>`;
}

export function callDetail(s, call) {
  const json = value => `<pre>${esc(JSON.stringify(value, null, 2))}</pre>`;
  return `<div class="lineup">${pill(`HTTP ${call.status}`, call.status === 200 ? 'good' : 'bad')}
    ${pill(`${call.duration_ms} ms`)}${call.replay ? pill('Replayed', 'gold') : ''}${flight(s, call.ticket)}</div>
    <p>${esc(call.caller)} &rarr; ${esc(vendors[call.vendor]?.[0])} / ${time(call.at)}</p>
    <h3>POST /vendors/${esc(call.vendor)}/${esc(call.op)}</h3>${json(call.request)}
    <h3>Response</h3>${json(call.response)}`;
}
