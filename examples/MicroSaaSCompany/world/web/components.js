import { icon, mark } from './icons.js';

export const esc = value => String(value ?? '').replace(/[<>&"']/g, c => `&#${c.charCodeAt(0)};`);
export const num = value => Number(value).toLocaleString('en-US');
export const usd = value => `${value < 0 ? '-' : ''}$${num(Math.abs(value))}`;
export const day = value => value < 0 ? `D${value}` : `Day ${value}`;
export const time = at => new Date(at).toLocaleTimeString('en-GB');
export const latest = rows => rows.slice().reverse();
export const btn = (doIt, label, glyph, style = '') =>
  `<button class="btn ${style}" data-do="${esc(doIt)}">${glyph ? icon(glyph, 16) : ''}${esc(label)}</button>`;
export const link = (page, label, glyph, style = '') =>
  `<a class="btn ${style}" href="#${page}">${glyph ? icon(glyph, 16) : ''}${esc(label)}</a>`;
export const flight = (s, key) =>
  `<a class="flight" target="_blank" rel="noopener" title="View flight in Mission Control"
    href="${s.org}/mission/#flights?org=local&correlation=${encodeURIComponent(key)}">${esc(key)}${icon('exit', 12)}</a>`;
export const pill = (text, tone = '') => `<span class="pill ${tone}">${esc(text)}</span>`;
export const status = text => pill(text, ['Live', 'Passed', 'Shipped', 'Settled', 'Paid', 'Campaign live', 'Merged', 'Delivered',
  'Refund settled', 'Healthy', 'Resolved'].includes(text) ? 'good' : /blocked|fail|rejected|declined|rolled|not funded|incident/i.test(text) ? 'bad' : 'gold');
export const heading = (title, right = '', glyph = '') =>
  `<div class="heading"><h2>${glyph ? icon(glyph) : ''}${esc(title)}</h2>${right}</div>`;
export const empty = (title, detail, action = '', glyph = 'inbox') =>
  `<div class="empty">${mark(glyph, 23)}<h3>${esc(title)}</h3><p>${esc(detail)}</p>${action}</div>`;
export const table = (labels, rows) =>
  `<div class="table-scroll"><table><thead><tr>${labels.map(l => `<th>${esc(l)}</th>`).join('')}</tr></thead>
    <tbody>${rows.map(cells => `<tr>${cells.map(cell => `<td>${cell}</td>`).join('')}</tr>`).join('')}</tbody></table></div>`;

// The last update on a feature ticket may be an ad purchase or denial. Neither
// changes whether customers received the feature.
export function releaseFor(s, ticket) {
  const release = s.releases.find(r => r.ticket === ticket.id);
  if (!release) return null;
  const ad = s.campaigns.find(c => c.ticket === ticket.id);
  return {
    product: ticket.kind === 'Bug' ? `The fix went live in version 1.${release.version}.`
      : `${ticket.subject} became available to customers in version 1.${release.version}.`,
    marketing: ad ? `Marketing then paid ${usd(ad.budget)} to advertise the feature. ` +
      (ad.budget > 500 ? 'The founder approved the ad first.' : 'Ads up to $500 need no further approval.') : null,
  };
}

export function stats(items) {
  return `<div class="stats">${items.map(([name, value, note, glyph, color]) =>
    `<section class="card stat" style="--ink:${color || 'var(--green)'}">
       <div><span>${esc(name)}</span>${icon(glyph, 17)}</div>
       <strong>${esc(value)}</strong><small>${esc(note)}</small>
     </section>`).join('')}</div>`;
}

export function activity(s, vendor = '', limit = 8) {
  const rows = latest(s.events).filter(e => !vendor || e.vendor === vendor).slice(0, limit);
  return `<section class="card activity">${heading(vendor ? 'Service activity' : 'Live activity',
    `<span class="live"><i class="dot"></i> ${s.problem ? 'Connecting' : 'Listening'}</span>`)}
    ${rows.length ? `<div class="feed">${rows.map(e => `<article>${mark(e.vendor)}
        <div><b>${esc(e.title)}</b><p>${esc(e.detail)}</p>${e.ticket ? flight(s, e.ticket) : ''}</div>
        <small>${day(e.day)}<br>${time(e.at)}</small></article>`).join('')}</div>`
    : empty('Ready for work', 'Service events appear here as the company operates.', '', vendor)}</section>`;
}

export function decisions(s, gate) {
  if (gate.resolving) return pill('Applying decision', 'gold');
  const {kind, amount_usd} = gate.contextArgs;
  const approve = gate.roleName === 'TechLead' ? 'Approve release' :
    `Approve ${usd(amount_usd)} ${kind === 'Refund' ? 'refund' : 'campaign'}`;
  return `<div class="actions">${btn('approve:' + gate.taskId, approve, 'check', 'primary')}
    ${btn('reject:' + gate.taskId, 'Decline', '', 'decline')}</div>`;
}

export function approval(s, gate) {
  const ctx = gate.contextArgs;
  const key = gate.correlationId;
  const build = s.builds.find(b => b.hash === gate.boundHash);
  return `<section class="card gate">
    ${heading(gate.roleName + ' approval', flight(s, key), 'shield')}
    <h3>${esc(build ? s.tickets[key].subject : `${ctx.kind} / ${usd(ctx.amount_usd)}`)}</h3>
    <p>${esc(build?.summary ?? ctx.detail)}</p>
    ${build ? `<p>${status(build.status)} <code>${esc(gate.boundHash)}</code> &middot; Revision ${build.revision}</p>`
      : `<p>Cash if settled: <b>${usd(s.cash - ctx.amount_usd)}</b> &middot; Automatic limit: ${ctx.kind === 'Refund' ? '$100' : '$500'}</p>`}
    ${decisions(s, gate)}</section>`;
}

export function traffic(s, errors = false) {
  const dates = s.history.slice(-14);
  const series = dates.map(d => errors ? d.errors : d.paid + d.organic);
  const color = errors ? '#ff867d' : 'var(--green)';
  const top = Math.max(4, Math.ceil(Math.max(...series) * 1.12 / 4) * 4);
  const x = i => i * 550 / (dates.length - 1);
  const y = v => 166 - 156 * v / top;
  const path = series.map((value, i) => {
    if (!i) return `M0 ${y(value)}`;
    const mid = (x(i - 1) + x(i)) / 2;
    return `C${mid} ${y(series[i - 1])} ${mid} ${y(value)} ${x(i)} ${y(value)}`;
  }).join(' ');
  const last = series.at(-1);
  const label = errors ? 'Failed requests' : 'Market traffic';
  return `<section class="card chart" style="--ink:${color}">
    ${heading(label, pill('Last 14 days'))}
    <div class="chart-info"><strong>${num(series.reduce((sum, n) => sum + n, 0))}</strong>
      <span>${errors ? 'errors' : 'visits'}</span>${errors ? '' : '<div class="legend"><i></i>All traffic<i></i>Paid</div>'}</div>
    <div class="plot">
      <div class="axis">${[4, 3, 2, 1, 0].map(n => `<span>${num(top * n / 4)}</span>`).join('')}</div>
      <svg viewBox="0 0 550 176" preserveAspectRatio="none" role="img" aria-label="${label}: ${series.join(', ')}">
        <defs><linearGradient id="wash" x1="0" x2="0" y1="0" y2="1">
          <stop stop-color="currentColor" stop-opacity=".27"/><stop offset="1" stop-color="currentColor" stop-opacity="0"/>
        </linearGradient></defs>
        ${[0, 1, 2, 3, 4].map(n => `<path class="grid-line" d="M0 ${y(n * top / 4)}h550"/>`).join('')}
        <path fill="url(#wash)" d="${path} V166 H0 Z"/>
        <path class="line" d="${path}"/>
        ${errors ? '' : `<polyline class="line paid" points="${dates.map((d, i) => `${x(i)},${y(d.paid)}`).join(' ')}"/>`}
        <circle cx="550" cy="${y(last)}" r="7" fill="currentColor" opacity=".2"/>
        <circle cx="550" cy="${y(last)}" r="3.7" fill="currentColor"/>
        ${dates.map((d, i) => `<rect class="hit" x="${x(i) - 17}" y="0" width="35" height="168">
          <title>${day(d.day)}: ${num(series[i])}${errors ? ' errors' : ` visits, ${num(d.paid)} paid`}</title></rect>`).join('')}
      </svg>
    </div>
    <div class="x-axis">${[0, 3, 6, 9, 13].map(i => `<span>${i === 13 ? 'Today' : `${13 - i}d ago`}</span>`).join('')}</div>
    ${s.day < 13 ? '<small>Includes pre-launch telemetry.</small>' : ''}
  </section>`;
}
