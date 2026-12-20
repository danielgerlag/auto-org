import { icon, mark, vendors } from './icons.js';
import { activity, approval, btn, day, decisions, empty, esc, flight, heading, latest, link, num, pill, stats, status, table, traffic, usd } from './components.js';
import { plans, vendorView } from './vendors.js';
import { gallery, guideBar, walkthrough } from './walkthroughs.js';

const pages = { walkthroughs: 'Walkthroughs', overview: 'Dashboard', product: 'Customer app', inbox: 'Approvals', lab: 'Market simulator', present: 'Presenter view' };
const scenarios = {
  bootstrap: ['Bootstrap', 2000, '20 customers and a small operating budget. Start here.'],
  breakout: ['Rapid growth', 3500, 'High demand, low release risk and rising costs.'],
  crisis: ['Cash crunch', 320, 'Only three days of expenses in reserve.'],
  incident: ['Bad release', 2000, 'A deployed export has a latent scaling defect.'],
};
const profiles = { rehearsal: 'Rehearsal', bedrock: 'Amazon Bedrock', vertex: 'Google Vertex AI', github: 'GitHub Copilot', openrouter: 'OpenRouter', foundry: 'Foundry' };
export const pageName = page => Object.hasOwn(pages, page) ? pages[page] : Object.hasOwn(vendors, page) ? vendors[page][0] : null;
const totalCalls = s => Object.values(s.counts).reduce((n, c) => n + c, 0);
const role = g => g.roleName === 'TechLead' ? 'TechLead' : 'Founder';
const activeIssues = s => s.incidents.filter(i => i.resolved === null);
const mission = s => `<a href="${s.org}/mission" class="btn mission" target="_blank" rel="noopener">Mission Control ${icon('exit', 15)}</a>`;

export function sidebar(s, page) {
  function nav(id, label, count, vendor = false) {
    return `<a href="#${id}" ${page === id ? 'aria-current="page"' : ''}>
      ${vendor ? mark(id, 16) : icon(id, 18)}${label}${count ? `<span class="count">${num(count)}</span>` : ''}</a>`;
  }
  return `<a class="logo" href="#overview"><span>${icon('pulse', 26)}</span>PulseMetrics</a>
    <nav><div class="eyebrow">Workspace</div>
      ${Object.entries(pages).map(([id, label]) => nav(id, label, id === 'inbox' ? s.gates.length : 0)).join('')}
      <div class="eyebrow">Vendor Apps <span>07</span></div>
      ${Object.keys(vendors).map(id => nav(id, vendors[id][0], s.counts[id], true)).join('')}
      <div class="nav-end"><button data-do="calls">${icon('calls')}API inspector<span class="count">${totalCalls(s)}</span></button></div>
    </nav>
    ${mission(s)}
    <div class="profile">${mark('box', 19)}<div><b>${profiles[s.profile]}</b><small title="${esc(s.model)}">${esc(s.model)}</small></div>
      <i class="dot ${s.problem ? 'offline' : ''}"></i></div>`;
}

export function bar(s, page) {
  if (s.guide) return guideBar(s, page);
  const present = page === 'present';
  return `${present ? `<a href="#overview" class="logo"><span>${icon('pulse', 26)}</span>PulseMetrics</a>
      ${pill(profiles[s.profile])}` : `<button class="icon-btn hamburger" data-do="menu" aria-label="Toggle navigation">${icon('menu', 20)}</button>
    <button class="run" data-do="new" title="New run or scenario">${icon('layers')}<span>Run ${String(s.run).padStart(2, '0')}</span>
      <span class="slash">/</span><b>${scenarios[s.scenario][0]}</b>${icon('down', 14)}</button>`}
    ${present ? link('walkthroughs', 'Walkthroughs', 'compass', 'quiet') : ''}
    <div class="clock"><span class="date">${icon('calendar', 16)}${day(s.day)}</span>
      <div class="clock-controls">
      <button data-do="speed:${s.speed ? 0 : 1}" aria-label="${s.speed ? 'Pause' : 'Play'} market" title="${s.speed ? 'Pause' : 'Play'} market">
        ${icon(s.speed ? 'pause' : 'play', 15)}<span>${s.speed ? 'Pause' : 'Play'}</span></button>
      <select aria-label="Market speed" id="speed">${[1, 3, 6].map(n =>
    `<option value="${n}" ${s.speed === n ? 'selected' : ''}>${n}x</option>`).join('')}</select></div>
      ${btn('step', '1 day', 'plus')}
      <button class="icon-btn" data-do="settings" aria-label="Adjust market conditions" title="Market conditions">${icon('lab')}</button>
    </div>${present ? link('overview', 'Exit', 'close') : mission(s)}`;
}

function story(s, present = false) {
  const gate = s.gates[0];
  const job = s.jobs.find(j => !j.error);
  const ticket = s.tickets[gate?.correlationId ?? job?.ticket] || Object.values(s.tickets).at(-1);
  const billing = ticket?.kind === 'Refund';
  const planning = !gate && job?.message === 'WeeklyReview';
  const released = s.releases.some(r => r.ticket === ticket?.id);
  let steps = billing ?
    [['helpdesk', 'Support'], ['ledgerly', 'Treasury'], ['shield', 'Founder', 'inbox'], ['payflow', 'Refund']] :
    [['helpdesk', 'Support'], ['forge', 'Forge'], ['buildcloud', 'BuildCloud'], ['shield', 'TechLead', 'inbox'],
      ['rocket', 'Release', 'product'], ['adsphere', 'AdSphere']];
  if (ticket?.kind === 'Bug') steps = [...steps.slice(0, 5), ['signal', 'Recovery']];
  if (billing && ticket.amount <= 100) steps.splice(2, 1);
  if (ticket?.kind === 'Screening') steps = [['helpdesk', 'Helpdesk'], ['shield', 'Screening', 'inbox']];
  if (gate?.roleName === 'Founder' && !billing) steps[5] = ['shield', 'Founder', 'inbox'];
  let stage = 0;
  let title = 'Ship your first feature';
  let desc = 'Follow a customer request through CI, human approval and a paid launch.';
  let label = 'Feature launch';
  let action = btn('feature:csv', 'Request CSV export', 'arrow', 'primary forward');
  let mood = 'ready';
  if (gate) {
    const ctx = gate.contextArgs;
    title = `${role(gate)} approval needed`;
    label = `Decision / ${gate.correlationId}`;
    desc = gate.roleName === 'TechLead'
      ? `${ticket.subject} passed CI. Deploy build ${gate.boundHash} to production?`
      : `${ctx.kind} of ${usd(ctx.amount_usd)} exceeds the ${ctx.kind === 'Refund' ? '$100' : '$500'} limit. ${ctx.detail}`;
    stage = billing ? 2 : gate.roleName === 'TechLead' ? 3 : 5;
    mood = 'pending';
    action = decisions(s, gate);
  } else if (job) {
    mood = 'working';
    label = `In flight / ${job.ticket}`;
    stage = { Engineering: 1, 'In CI': 2, Revising: 1, 'In review': 3, Deploying: 4, Shipped: 5 }[ticket?.status] ?? 0;
    title = ticket?.status === 'Revising' ? 'CI caught a defect' : ticket?.status === 'Deploying' ? 'Testing the canary'
      : ticket?.status === 'Shipped' ? (ticket.kind === 'Bug' ? 'Checking recovery' : 'Preparing a campaign') : ticket?.status === 'In CI' ? 'Running the test suite'
      : stage === 1 ? 'Building a candidate' : 'Support is triaging';
    desc = s.events.findLast(e => e.ticket === job.ticket)?.detail || 'Processing this case.';
    if (planning) {
      steps = [['ledgerly', 'Books'], ['market', 'Operations', 'lab'], ['forge', 'Backlog']];
      stage = 1;
      title = 'Reviewing the business';
    }
    action = flight(s, job.ticket);
  } else if (s.insolvent) {
    stage = -1;
    label = 'Cash crunch';
    title = 'Operations halted';
    desc = 'Cash cannot cover the next operating expense. Compare this run or try another strategy.';
    action = btn('new', 'Start a new run', 'refresh', 'primary');
  } else if (ticket) {
    stage = steps.length;
    label = `Outcome / ${ticket.id}`;
    title = ticket.status;
    desc = ticket.resolution || ticket.subject;
    action = btn('events', 'Inject another event', 'bolt', 'primary');
    if (['Campaign live', 'Shipped'].includes(ticket.status)) {
      title = ticket.kind === 'Bug' ? 'Production recovered' : `${ticket.subject} is live`;
      action = `${link('product', 'Try the product', 'product', 'primary')}${btn('step', 'Advance a day', 'arrow')}`;
      if (present && ticket.target === 'csv') {
        action = ticket.kind === 'Bug'
          ? btn('large', 'Retry 10,001 rows', 'download', 'primary') + btn('refund:250', 'Request $250 refund', 'payflow')
          : btn('export', 'Download CSV', 'download', 'primary') + btn('large', 'Export 10,001 rows', 'download');
      }
    } else if (ticket.status === 'Refund settled') {
      title = `${usd(ticket.amount)} refunded`;
      action = link('payflow', 'View payment', 'payflow', 'primary');
    } else {
      stage = ticket.status === 'Blocked' ? 1 : ticket.status === 'Rolled back' ? 4 : released ? 5
        : billing ? (ticket.status === 'Not funded' ? 1 : ticket.status === 'Rejected' ? 2 : steps.length - 1)
        : ticket.status === 'CI failed' ? 2 : 3;
      mood = 'stopped';
    }
  } else if (s.features.includes('csv')) {
    title = 'A release is under pressure';
    desc = 'An enterprise account needs a 10,001-row report. Try the export, then help Engineering respond.';
    action = link('product', 'Open customer app', 'product', 'primary');
    stage = 4;
  }
  return `<section class="story ${mood}">
    <div class="story-copy">
      <div class="eyebrow"><i class="dot"></i>${esc(label)}</div>
      <h2>${esc(title)}</h2><p>${esc(desc)}</p><div class="story-actions">${action}</div>
    </div>
    <div class="route" style="--steps:${steps.length}">${steps.map(([id, name, page], i) =>
    `<a href="#${page || id}" class="node ${i === stage ? 'current' : i < stage ? 'passed' : ''}" style="--ink:${vendors[id]?.[1] || 'var(--green)'}">
       <span>${icon(id, 24)}${i < stage ? `<i>${icon('check', 10)}</i>` : ''}</span><b>${name}</b>
     </a>`).join('')}</div></section>`;
}

export function evidence(s) {
  const proof = s.proof;
  return `<p>AutoOrg explored <b>${num(proof.exploredStates)} states</b> and ${num(proof.transitionsExplored)} transitions at startup.</p>
    <p>These are bounded checks of the company specification, not a guarantee about live models, market outcomes or external services.</p>
    ${table(['Property', 'Finite model'], proof.propertiesProved.map(name => [`<code>${esc(name)}</code>`, status('Passed')]))}
    ${mission(s)}`;
}

function presenter(s) {
  const call = s.receipt;
  const proof = s.proof;
  const result = call?.response?.result;
  const response = call?.response?.error ?? (typeof result === 'object' ? JSON.stringify(result, null, 2) : String(result));
  return `<div class="page-title"><div class="identity"><h1>AutoOrg in action</h1>
      ${proof?.passed ? btn('proof', `${proof.propertiesProved.length} bounded checks passed`, 'shield', 'quiet') : ''}</div>
      ${btn('events', 'Inject event', 'bolt')}</div>
    ${story(s, true)}
    <div class="pair">
      <section class="card receipt">
        ${heading('Latest vendor call', btn('calls', `${totalCalls(s)} calls`, 'calls'))}
        ${call ? `<div class="lineup">${mark(call.vendor)}<b>${esc(call.caller)}</b>${icon('arrow', 16)}
          <b>${esc(vendors[call.vendor][0])}</b>${flight(s, call.ticket)}</div>
          <button class="endpoint" data-do="detail:${call.id}"><span>POST</span> /vendors/${esc(call.vendor)}/${esc(call.op)} ${icon('exit', 15)}</button>
          <div class="payload"><pre>${esc(JSON.stringify(call.request.args, null, 2))}</pre>
            <pre><b class="${call.status === 200 ? 'ok' : 'negative'}">HTTP ${call.status} / ${call.duration_ms} ms</b>\n${esc(response)}</pre></div>` :
        empty('Listening for HTTP requests', 'The company calls the vendors over loopback. Watch the actual arguments and receipts here.', '', 'calls')}
      </section>${activity(s, '', 5)}</div>`;
}

function overview(s, present = false) {
  const m = s.metrics;
  const net = m.cash - s.opening;
  const last = s.history.at(-1);
  const runway = s.config.expenses ? `${Math.floor(m.cash / s.config.expenses)} days at current costs` : 'No operating expense';
  const metrics = stats([
      ['Treasury', usd(m.cash), net ? `${net > 0 ? '+' : ''}${usd(net)} since start` : runway, 'wallet'],
      ['Recurring revenue', usd(m.mrr), 'Monthly subscriptions', 'market', '#a990ff'],
      ['Paying customers', num(m.customers), `${m.churn} churned this run`, 'people', '#65bfff'],
      ['Daily traffic', num(last.organic + last.paid), `${num(last.organic)} organic / ${num(last.paid)} paid`, 'signal', '#ffc16e'],
    ]);
  if (present) return presenter(s) + metrics;
  return `<div class="page-title"><h1>Company overview</h1><div class="actions">
      ${link('walkthroughs', 'Walkthroughs', 'compass', 'quiet')}${link('present', 'Present', 'present', 'quiet')}${btn('events', 'Inject event', 'bolt')}</div></div>
    ${story(s)}
    ${metrics}
    <div class="pair">${traffic(s)}${activity(s)}</div>
    <div class="pair">${plans(s)}
      <section class="card">${heading('API inspector', btn('calls', `All calls (${totalCalls(s)})`, 'calls'))}
        ${s.calls.length ? s.calls.slice(0, 4).map(c => `<button class="mini-call" data-do="detail:${c.id}">
          ${mark(c.vendor)}<span>${esc(c.op)}</span>${pill(c.status, c.status === 200 ? 'good' : 'bad')}${icon('next', 14)}</button>`).join('') :
        '<p>Inspect real HTTP requests from the company as they arrive at each vendor.</p>'}</section></div>`;
}

function product(s) {
  const has = code => s.features.includes(code);
  const down = code => activeIssues(s).some(i => i.target === code);
  const releases = latest(s.releases);
  const pending = Object.values(s.tickets).find(t => !t.closed && t.target === 'csv');
  return `<div class="page-title"><h1>Customer app</h1>${btn('request', 'Request a feature', 'plus')}</div>
    <section class="product">
      <div class="product-bar"><b>${icon('pulse', 22)}PulseMetrics</b><code>app.pulsemetrics.example</code>${pill(`v1.${s.version}`)}</div>
      <div class="product-body">
        <div class="page-title"><div><div class="eyebrow">Orbit Labs / Enterprise</div><h2>Product analytics</h2></div>
          <div class="actions">${has('csv') ? btn('export', 'Download CSV', 'download', 'primary') + btn('large', 'Export 10,001 rows', 'download')
    : pending ? link('overview', 'Request in progress', 'clock') : btn('feature:csv', 'Request CSV export', 'plus')}</div></div>
        ${down('api') ? empty('503 / Analytics unavailable', 'Your team has reported this service interruption.', link('signal', 'View incident', 'signal'), 'warning') :
    `<div class="pair">${traffic(s)}
          <section class="card">${heading('Release notes', status(activeIssues(s).length ? 'Incident' : 'Healthy'))}
            ${down('csv') ? '<p class="negative">Large exports are temporarily unavailable. Smaller downloads still work.</p>' : ''}
            ${releases.map(r => `<div class="case">${pill(`v1.${r.version}`)}<h3>${esc(r.title)}</h3><small>${day(r.day)}</small></div>`).join('')}
            ${s.scenario === 'incident' ? '<div class="case"><b>v1.1 / CSV export</b></div>' : ''}
            <div class="case"><b>v1.0 / Analytics dashboard</b><p>Measure visitor trends across organic and paid traffic.</p></div>
          </section></div>`}
        ${has('webhooks') ? `<section class="card">${heading('Webhook inspector')}
          ${down('webhooks') ? '<p class="negative">Events missing. Signal is investigating.</p>' :
    table(['Event', 'When', 'Latency', 'Delivery'], latest(s.deliveries).map(d =>
      [esc(s.tickets[d.ticket].subject), day(d.day), `${num(d.duration_ms)} ms`, status(d.status)]))}</section>` : ''}
        ${has('audit') ? `<section class="card">${heading('Audit trail', '<input id="audit-query" placeholder="Search activity" aria-label="Search audit trail">')}
          ${down('audit') ? '<p class="negative">Search unavailable. Signal is investigating.</p>' :
    `<div id="audit-results">${table(['Day', 'Service', 'Change'], latest(s.events).map(e => [e.day, esc(e.vendor), esc(e.title)]))}</div>`}</section>` : ''}
      </div>
    </section>`;
}

function inbox(s) {
  return `<div class="page-title"><h1>Approvals</h1>${mission(s)}</div>
    <div class="pair"><div class="stack">${s.gates.length ? s.gates.map(g => approval(s, g)).join('') :
    `<section class="card">${empty('No pending decisions', 'Release candidates and high-value spending requests will wait here.',
      btn('events', 'Inject event', 'bolt'), 'shield')}</section>`}</div>
    <section class="card">${heading('Company rules', s.proof?.passed ? btn('proof', 'Bounded checks', 'shield') : '')}
      ${[['TechLead', 'Only a passing build with approval for its exact hash can deploy.'],
         ['Founder', 'Review every refund over $100 and campaign over $500.'],
         ['Treasury', 'Check the available balance again at settlement.'],
         ['Marketing', 'Wait for BuildCloud to confirm the release. Screen every headline.']].map(([k, v]) =>
      `<div class="case"><h3>${k}</h3><p>${v}</p></div>`).join('')}</section></div>`;
}

function lab(s) {
  return `<div class="page-title"><h1>Market simulator</h1>${btn('new', 'New run', 'plus', 'primary')}</div>
    <div class="pair">
      <section class="card">${heading(scenarios[s.scenario][0], pill(`Seed ${s.seed}`))}
        <p>${scenarios[s.scenario][2]}</p>
        ${table(['Market conditions', 'Value'], [['Visitors / day', s.config.demand], ['Competition', `${s.config.competition}%`],
    ['Enterprise mix', `${s.config.enterprise}%`], ['Pro subscription', usd(s.config.price)], ['Daily costs', usd(s.config.expenses)],
    ['Release risk', `${s.config.risk}%`], ['Engineering speed', `${s.config.velocity}x`], ['Strategy', s.policy]])}
        ${btn('settings', 'Adjust conditions', 'lab')}</section>
      <div class="stack"><section class="card">${heading('Simulation clock', pill(s.speed ? `Playing / ${s.speed}x` : 'Paused'))}
        <p>One simulated day takes 12 seconds at 1x. The clock pauses every 30 days. Deliveries and approval deadlines use real time.</p>
        <div class="actions">${[0, 1, 3, 6].map(n => btn(`speed:${n}`, n ? `${n}x` : 'Pause', '', n === s.speed ? 'primary' : '')).join('')}${btn('step', '1 day', 'plus')}</div>
      </section>${plans(s)}</div>
    </div>
    <section class="card">${heading('Compare companies', btn('new', 'Try another strategy', 'refresh'))}
      <p>Replay a seed to compare companies under the same demand shocks. Compare at the same day and starting cash.</p>
      ${table(['Run', 'Scenario', 'Seed', 'Strategy', 'Day', 'Opening', 'Cash', 'MRR', 'Ad spend', 'Customers', 'Churn', 'Errors'],
    [{...s, ...s.metrics}, ...s.comparison].map(r => [`#${r.run}`, scenarios[r.scenario][0], r.seed, r.policy, r.day, usd(r.opening), usd(r.cash), usd(r.mrr), usd(r.spend), r.customers, r.churn, r.errors]))}
    </section>
    <section class="card">${heading('Inject an event')}${events(s)}</section>`;
}

export function pageView(s, page) {
  const gate = s.gates[0];
  const banner = gate && !s.guide && !['overview', 'inbox', 'present', 'walkthroughs'].includes(page) ?
    `<a class="notice" href="#inbox">${icon('shield')}${role(gate)} approval waiting / ${esc(gate.correlationId)} ${icon('arrow')}</a>` : '';
  const faults = s.jobs.filter(j => j.error).map(j => `<div class="notice error">${icon('warning')}
    <div>${flight(s, j.ticket)} ${esc(j.error)}</div>${btn('retry:' + j.id, 'Retry delivery', 'refresh')}</div>`).join('');
  const alerts = [s.surge ? `Traffic surge: ${s.surge} days` : '', s.outage ? `Payment outage: ${s.outage} days` : '',
    s.fail_next ? 'Next deployment will roll back' : '', s.insolvent ? 'Out of cash' : ''].filter(Boolean);
  const screen = id => Object.hasOwn(vendors, id) ? vendorView(s, id) :
    { overview, present: data => overview(data, true), product, inbox, lab }[id](s);
  const content = page === 'walkthroughs' ? (s.guide ? walkthrough(s, screen) : gallery(s)) :
    s.guide ? `<div class="tour-surface">${screen(page)}</div>` : screen(page);
  return `${banner}${faults}${alerts.length && !s.guide ? `<div class="notice">${icon('bolt')}${alerts.join(' / ')}</div>` : ''}${content}`;
}

export function events(s) {
  const available = Object.keys(s.catalog).some(code => !s.features.includes(code));
  const choices = [
    ['request', 'helpdesk', 'Feature request', 'Write a ticket as a customer', !available],
    ['incident:api', 'signal', 'API incident', 'Report analytics errors to Support'],
    ['refund:250', 'payflow', '$250 refund', 'Needs Founder approval'],
    ['refund:49', 'payflow', '$49 refund', 'Within the automatic limit'],
    ['surge', 'market', 'Traffic surge', '4x demand for three days'],
    ['enterprise', 'people', 'Enterprise signup', '$250 monthly subscription'],
    ['outage', 'warning', s.outage ? 'Restore payments' : 'Payment outage', 'Toggle a two-day disruption'],
    ['rollback', 'buildcloud', s.fail_next ? 'Restore canary' : 'Fail next canary', 'Roll back before marketing'],
    ['injection', 'shield', 'Suspicious ticket', 'Exercise inbound screening'],
    ['review', 'ledgerly', 'Operating review', 'Review demand, budget and cash'],
  ];
  return `<div class="events">${choices.map(([action, glyph, name, desc, disabled]) =>
    `<button data-do="${action}" ${disabled ? 'disabled' : ''}>${mark(glyph, 20)}<span><b>${name}</b><small>${desc}</small></span></button>`).join('')}</div>`;
}

export function form(s, type) {
  let fields;
  if (type === 'new') {
    fields = `<div class="scenarios">${Object.entries(scenarios).map(([id, [name, cash, description]]) =>
      `<label><input type="radio" name="scenario" value="${id}" data-capital="${cash}" ${s.scenario === id ? 'checked' : ''}>
       <span><b>${name}</b><small>${description}</small></span></label>`).join('')}</div>
      <div class="fields"><label>Seed<input type="number" name="seed" required min="0" max="999999" value="${s.seed}"></label>
      <label>Starting cash ($)<input type="number" name="cash" required min="1" max="100000" value="${s.opening}"></label></div>
      <label>Acquisition strategy<select name="policy">${Object.entries({lean:'Lean / $120 launch', balanced:'Balanced / $300 launch', growth:'Growth / $750 launch'}).map(([id, name]) =>
        `<option value="${id}" ${s.policy === id ? 'selected' : ''}>${name}</option>`).join('')}</select></label>
      <p>Archives the current score for comparison. Finish any pending work and approvals first.</p>`;
  } else if (type === 'settings') {
    fields = [['demand', 'Base visitors / day', 20, 600], ['competition', 'Competition (%)', 50, 200],
      ['enterprise', 'Enterprise mix (%)', 0, 40], ['price', 'New Pro price ($)', 19, 99],
      ['expenses', 'Daily operating costs ($)', 0, 250], ['risk', 'Defect probability (%)', 0, 100],
      ['velocity', 'Engineering speed', 1, 5]].map(([name, label, min, max]) =>
      `<label class="slider"><span>${label}</span><input type="range" name="${name}" min="${min}" max="${max}" value="${s.config[name]}">
      <output>${s.config[name]}</output></label>`).join('');
  } else {
    const available = Object.entries(s.catalog).filter(([id]) => !s.features.includes(id) &&
      !Object.values(s.tickets).some(t => t.target === id && !t.closed));
    if (!available.length) return empty('Roadmap covered', 'Every capability is shipped or in progress.', '', 'forge');
    fields = `<label>Requested capability<select name="target">${available.map(([id, name]) =>
      `<option value="${id}">${esc(name)}</option>`).join('')}</select></label>
      <label>Customer message (optional)<textarea name="text" maxlength="500" rows="4" placeholder="Describe the use case or leave blank for a sample request."></textarea></label>
      <p>Use fictional details. Live profiles send the message to your selected model provider.</p>`;
  }
  return `<form data-kind="${type}">${fields}<div class="actions"><button class="btn primary" type="submit">
    ${{new: 'Start new company', settings: 'Apply conditions', request: 'Send request'}[type]} ${icon('arrow', 16)}</button></div></form>`;
}
