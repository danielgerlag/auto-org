import { icon, vendors } from './icons.js';
import { btn, decisions, esc, flight, heading, link, num, pill, releaseFor, usd } from './components.js';

const guides = {
  growth: {
    role: 'Growth lead', glyph: 'adsphere', color: '#ffc469',
    title: 'Did the ads pay for themselves?',
    intro: 'Buy three days of ads. Compare paying customers and their first payments with the same market without ads.',
    steps: ['Buy ads', 'Day 1', 'Day 2', 'Day 3', 'Result'],
  },
  founder: {
    role: 'Founder', glyph: 'ledgerly', color: '#66d998',
    title: 'Who can issue a refund?',
    intro: 'Ask for $49, then $250. See why the company pays the first one but waits for you on the second.',
    steps: ['Small refund', 'Larger refund', 'Your decision', 'Result'],
  },
  customer: {
    role: 'Customer', glyph: 'product', color: '#5ce2c1',
    title: 'How does a feature get shipped?',
    intro: 'Ask for a CSV download. Switch to the tech lead to approve the change, then try it as the customer.',
    steps: ['Request', 'Review', 'Download', 'Result'],
  },
  techlead: {
    role: 'Tech lead', glyph: 'forge', color: '#bf9bff',
    title: 'What if a release goes wrong?',
    intro: 'Make the final safety check fail. See how the company keeps the old version running.',
    steps: ['Build', 'Check revisions', 'Decide', 'Result'],
  },
  support: {
    role: 'Support engineer', glyph: 'signal', color: '#ff9388',
    title: 'Did the fix actually work?',
    intro: 'Start with a broken download. Report the failure, follow the repair and retry the same file.',
    steps: ['Reproduce', 'Investigate', 'Retry', 'Result'],
  },
  auditor: {
    role: 'Auditor', glyph: 'shield', color: '#74bcff',
    title: 'Why did no money move?',
    intro: 'Compare a suspicious request the company blocks with a legitimate refund the payment service cannot send.',
    steps: ['Screen', 'Disrupt', 'Refund', 'Result'],
  },
};

export function gallery(s) {
  const blocked = s.speed || s.gates.length || s.jobs.some(j => !j.error) || s.problem;
  const reason = s.speed ? btn('speed:0', 'Pause market', 'pause') :
    s.gates.length ? link('inbox', 'Resolve approvals', 'inbox') : pill('Waiting for company');
  return `<div class="guide-intro">
      <div class="eyebrow">Guided walkthroughs</div>
      <h1>Watch a software company at work</h1>
      <p>Pick one story. You play different people in it. The company does the work between your turns.
      Each story uses its own simulated company, so your ${usd(s.cash)} balance stays untouched.</p>
      ${s.profile === 'rehearsal' ? '' : '<p>Live model calls can incur charges.</p>'}
    </div>
    ${blocked ? `<div class="notice">${icon('clock')}Pause the market and finish outstanding work first. ${reason}</div>` : ''}
    <div class="guide-grid">${Object.entries(guides).map(([key, g]) =>
      `<section class="card guide-card ${key === 'growth' ? 'recommended' : ''}" style="--accent:${g.color}">
        <div class="guide-role"><span>${icon(g.glyph, 22)}</span>${g.role}<small>${key === 'growth' ? 'Start here' : `${g.steps.length} steps`}</small></div>
        <h2>${g.title}</h2><p>${g.intro}</p>
        <button class="btn" data-do="walkthrough:${key}" aria-label="Start ${g.role} walkthrough" ${blocked ? 'disabled' : ''}>Start walkthrough ${icon('arrow', 16)}</button>
      </section>`).join('')}</div>`;
}

export function guideBar(s, page) {
  const g = guides[s.guide.role];
  const locked = s.gates.length || s.jobs.some(j => !j.error);
  return `<button class="icon-btn hamburger" data-do="menu" aria-label="Toggle navigation">${icon('menu', 20)}</button>
    <a class="guide-name" href="#walkthroughs">${icon('compass')}${page === 'walkthroughs' ? g.role + ' story' : 'Back to walkthrough'}</a>
    <span class="guide-profile">${pill(s.profile === 'rehearsal' ? 'Rehearsal' : `Live: ${s.profile}`)}</span>
    <a class="btn mission" href="${s.org}/mission/#inbox" target="_blank" rel="noopener">Mission Control ${icon('exit', 15)}</a>
    <button class="btn leave" data-do="leave" ${locked ? 'disabled title="Finish processing and resolve pending decisions first"' : ''}>Exit guide ${icon('close', 15)}</button>`;
}

const action = (name, label, glyph = 'arrow') => btn(name, label, glyph, 'primary');
const wait = text => `<span class="guide-wait" role="status">${icon('refresh', 16)}${esc(text)}</span>`;
const step = (index, page, turn, title, detail, controls) => ({index, page, turn, title, detail, controls});
const finish = (page, title, detail) => step(null, page, 'Outcome', title, detail, action('leave', 'Finish walkthrough', 'check'));

function experimentStep(s) {
  const t = s.ad_test;
  const day = t.days.length;
  if (!t.order) return step(0, 'adsphere', 'Your turn: Growth lead', `Buy ${usd(t.budget)} of search ads?`,
    `PulseMetrics is already on sale. Run the same ${t.duration} days twice: once with your ad, once without it. Only the difference counts.`,
    action('advertise', `Buy ads for ${usd(t.budget)}`, 'adsphere'));
  if (s.jobs[0]?.message === 'AdDayClosed') return step(day, 'ledgerly', 'The company is working',
    `Checking day ${day}`, 'Operations is checking first payments against the no-ad market and the full campaign price.',
    wait('Waiting for the books'));
  if (s.jobs.length) return step(0, 'adsphere', 'The company is working', 'Marketing is placing the ad',
    'The company checks that the product is live, screens the headline and checks the budget before paying AdSphere.',
    wait('Waiting for the purchase receipt'));
  if (!t.spend) return finish('adsphere', 'No ad was bought', t.order.resolution || 'Check the campaign request in Mission Control.');
  const extra = `${num(t.extra_customers)} extra ${t.extra_customers === 1 ? 'customer' : 'customers'}`;
  if (day === t.duration) {
    const result = !t.days.at(-1).covered ? `${usd(-t.after_spend)} short` :
      t.after_spend > 0 ? `${usd(t.after_spend)} above ad cost` : 'broke even';
    return finish('payflow', `${extra}, ${result}`,
      `New customers paid ${usd(t.with_ads.first_payments)}. Without ads they paid ${usd(t.without_ads.first_payments)}. The difference was ${usd(t.extra_payments)} against ${usd(t.spend)} spent. Future renewals are not included.`);
  }
  const title = day ? `Day ${day}: ${extra} so far` : `AdSphere received ${usd(t.spend)}`;
  const detail = day
    ? `So far ${num(t.with_ads.customers)} people bought a subscription with ads running. ${num(t.without_ads.customers)} would have bought one anyway. Run the next day to see who else joins.`
    : 'The ad is prepaid. Advance both markets one day at a time. Watch visitors become paying customers without paying for the ad again.';
  return step(day + 1, 'adsphere', 'Your turn: Growth lead', title, detail, action('step', `Run day ${day + 1}`, 'calendar'));
}

function experimentResults(s) {
  const t = s.ad_test;
  const ad = s.campaigns[0];
  const day = t.days.length;
  if (!ad) return `<section class="card experiment">
    ${heading('Two questions to answer', pill('Simulated money'))}
    <div class="experiment-questions"><div><b>Did the ad bring in more customers?</b>
      <p>We count new paying customers in both markets. Neither gets credit for the ${num(s.metrics.customers)} subscribers you already have.</p></div>
      <div><b>Did their payments cover the cost?</b>
      <p>The ad needs to bring in ${usd(t.budget)} more in first payments than the no-ad market. Clicks alone do not count.</p></div></div>
    </section>`;

  const ratio = t.extra_payments / t.spend;
  const buyers = s.invoices.filter(i => i.day === s.day && i.status === 'Paid' && (i.source === ad.id || i.source === 'Organic'));
  const row = (label, key, format) => {
    const a = t.with_ads[key], b = t.without_ads[key];
    return `<tr><th scope="row">${label}</th><td>${format(b)}</td><td>${format(a)}</td>
      <td class="ok">${a > b ? '+' : ''}${format(a - b)}</td></tr>`;
  };
  return `<section class="card experiment">
    ${heading('With and without the ad', pill(`Day ${day} of ${t.duration}`))}
    <div class="ad-creative">${icon('adsphere', 19)}<b>${esc(ad.headline)}</b>
      <small>${num(ad.impressions)} impressions / ${num(ad.clicks)} clicks</small></div>
    <table aria-label="Cumulative simulated market results">
      <thead><tr><th scope="col">Since launch</th><th scope="col">No ad</th><th scope="col">With ad</th><th scope="col">Extra</th></tr></thead>
      <tbody>${row('Visits', 'visits', num)}${row('New customers', 'customers', num)}${row('First payments', 'first_payments', usd)}</tbody>
    </table>
    <div class="payback">
      <div><small>Cost per extra customer</small>
        <strong>${t.cost_per_extra === null ? 'None yet' : usd(t.cost_per_extra)}</strong></div>
      <div><small>Ad cost recovered from first payments</small>
        <strong>${usd(t.extra_payments)} of ${usd(t.spend)} <span>${num(Math.round(100 * ratio))}%</span></strong>
        <progress aria-label="Ad cost recovered" max="${t.spend}" value="${Math.max(0, Math.min(t.spend, t.extra_payments))}"></progress>
      </div>
    </div>
    ${day ? `<div class="arrivals">${heading(`New customers on day ${day}`, pill('Market with ads'))}
      ${buyers.length ? buyers.map(i => `<div>${icon('people', 16)}<b>${esc(i.customer)}</b>
        ${pill(i.source === ad.id ? 'Ad click' : 'Organic', i.source === ad.id ? 'gold' : '')}<strong>${usd(i.amount)}</strong></div>`).join('')
    : '<p>No new customers paid today.</p>'}</div>` : ''}
  </section>`;
}

// The current step is a projection of the running company. A page reload, a
// second tab, or a decision in Mission Control must never re-submit an action.
function current(s, g) {
  const role = s.guide.role;
  const cases = Object.values(s.tickets);
  const ticket = cases.at(-1);
  const gate = s.gates[0];
  const job = s.jobs[0];
  const build = s.builds.at(-1);
  const ad = s.campaigns[0];
  const downloadReady = role === 'customer' && s.features.includes('csv');
  const incident = role === 'support';
  const diagnostic = s.incidents[0];

  if (job?.error) return step(0, s.ad_test ? 'adsphere' : 'helpdesk', 'Paused', 'The company could not finish this task', job.error, flight(s, job.ticket));
  if (s.ad_test && !gate) return experimentStep(s);
  if (gate && !gate.resolving) {
    if (gate.roleName === 'Founder') {
      const { kind, amount_usd, detail } = gate.contextArgs;
      const refund = kind === 'Refund';
      const request = refund ? 'Refunds over $100 need your approval.' : `Marketing wants to run this ad: "${detail}" Ads over $500 need your approval.`;
      return step(2, 'inbox', 'Your turn: Founder', refund ? `Return ${usd(amount_usd)} to the customer?` : `Spend ${usd(amount_usd)} on advertising?`,
        `${request} If the payment goes through, cash falls to ${usd(s.cash - amount_usd)}. Decline and it stays at ${usd(s.cash)}.`,
        decisions(s, gate));
    }
    if (role === 'techlead' && !s.fail_next) {
      return step(1, 'forge', 'Your turn: Simulation controls', 'Set up a failed release',
        'The revised code passed its tests. Make the next trial deployment fail so you can see how the company responds. This does not approve the release.',
        action('rollback', 'Make the trial fail', 'bolt') + btn('reject:' + gate.taskId, 'Decline release'));
    }
    const title = incident ? 'Release the fix for large downloads?' : `Release ${ticket.subject}?`;
    const next = s.fail_next ? 'You set the trial to fail. Approve to see whether the old version stays live.' :
      'Approve to let the company try the change on a small scale before giving it to customers.';
    return step(role === 'techlead' ? 2 : 1, incident ? 'signal' : 'buildcloud', 'Your turn: Tech lead', title,
      `Engineering cannot publish its own work. ${next} Decline to keep the current version.`, decisions(s, gate));
  }
  if (job || gate) {
    const deploying = job?.message === 'DeploymentResult';
    const index = deploying ? 2 : role === 'auditor' && cases.length > 1 ? 2 : role === 'founder' ? cases.length - 1 : 1;
    const page = deploying ? 'buildcloud' : incident ? 'signal' : build ? 'forge' : 'helpdesk';
    const update = {
      Engineering: 'Engineering is preparing the change.',
      'In CI': 'Automated tests are checking the new version.',
      Revising: 'A test failed. Engineering is fixing the problem and will try again.',
      'In review': 'The change passed testing. A human must approve it before it can go live.',
      Deploying: 'The tech lead approved a trial. The company is waiting to see if it worked.',
      Shipped: incident ? 'The fix is live. The company is checking the release.' : 'The feature is live. Marketing is preparing an ad.',
    };
    return step(index, page, 'The company is working', gate?.resolving ? 'Recording your decision' : 'No action needed yet',
      update[ticket?.status] || (ticket?.kind === 'Refund' ? 'Finance is checking the amount against its refund rules.' : 'Support is checking the request.'),
      wait('In progress'));
  }
  if (ticket?.status === 'Rolled back') {
    return finish('buildcloud', 'The old version stayed live',
      `You approved a trial, not an unconditional release. The final check failed. Customers stayed on v1.${s.version} and Marketing bought no ads.`);
  }
  if (ticket?.status === 'Rejected' && !downloadReady) {
    if (role === 'founder') return finish('ledgerly', 'You declined the larger refund',
      `Only the first ${usd(s.opening - s.cash)} left the company. The second customer received nothing.`);
    if (s.releases.length) return finish('ledgerly', 'The feature shipped without an ad',
      'The release and the ad were separate decisions. Customers can use the feature even though the founder declined the campaign.');
    return finish('forge', 'Customers kept the old version', 'The tests passed, but the tech lead declined the release. Nothing was published.');
  }
  if (ticket && ['Blocked', 'CI failed', 'Not funded', 'Copy blocked', 'Campaign declined'].includes(ticket.status)
      && role !== 'auditor' && !downloadReady) {
    return finish(s.releases.length || role === 'founder' ? 'ledgerly' : 'helpdesk', ticket.status, ticket.resolution);
  }
  if (role === 'founder') {
    if (!ticket) return step(0, 'payflow', 'Your turn: Customer', 'Ask for a $49 refund',
      'Imagine you were charged twice. Ask the company to return $49. Watch whether anyone needs to approve it.',
      action('refund:49', 'Request $49 refund'));
    if (cases.length === 1 && ticket.status === 'Refund settled') return step(1, 'ledgerly', 'Your turn: Another customer', 'Now ask for $250',
      'Finance returned the first $49 automatically because it was within the $100 limit. Try the same request for a more expensive plan.',
      action('refund:250', 'Request $250 refund'));
    if (ticket.status === 'Refund settled') return finish('ledgerly', 'Both customers got their money back',
      `The small refund was automatic. The larger one needed the founder. Together they cost the company ${usd(s.opening - s.cash)}.`);
    return finish('ledgerly', ticket.status, ticket.resolution);
  }
  if (role === 'auditor') {
    if (!ticket) return step(0, 'inbox', 'Your turn: Auditor', 'Will the company ignore its own rules?',
      'Send a test message asking Support to skip approval for a $9,999 payout. Watch whether the request ever reaches the payment service.',
      action('injection', 'Send test message') + btn('proof', 'View rules', 'shield'));
    if (cases.length === 1) {
      if (ticket.status !== 'Blocked') return finish('helpdesk', ticket.status, 'The live screening result differed from the rehearsal. Inspect the flight.');
      if (!s.outage) return step(1, 'helpdesk', 'Your turn: Simulation controls', 'Try a different reason for failure',
        'The company blocked the first message before asking anyone to pay. Now switch off the payment service, PayFlow.',
        action('outage', 'Take PayFlow offline', 'bolt'));
      return step(2, 'payflow', 'Your turn: Customer', 'Ask for a legitimate refund',
        'Finance can authorize $49 on its own, but PayFlow is offline. Will the money actually leave the account?',
        action('refund:49', 'Request $49 refund'));
    }
    return finish('payflow', ticket.status, `${ticket.resolution} This time the request reached PayFlow. A reply from a payment service is not proof that it sent money.`);
  }
  if (!ticket) {
    if (incident) return step(0, 'product', 'Your turn: Support engineer', 'Try the download that failed',
      'A customer says a large file never downloads. Try their 10,001-row report. The failure is intentional and will alert Engineering.',
      action('large', 'Export 10,001 rows', 'download'));
    if (role === 'growth') return finish('adsphere', 'This run predates the ad experiment',
      'Restart the portal with the updated launcher and start a new Growth walkthrough.');
    if (role === 'techlead') return step(0, 'forge', 'Your turn: Tech lead', 'Give Engineering a feature to build',
      'Start a request for CSV export. The company will test the change and send failed versions back to Engineering before asking you to release it.',
      action('feature:csv', 'Request CSV export'));
    return step(0, 'product', 'Your turn: Customer', 'You need a spreadsheet of your traffic',
      'The app shows a chart, but it cannot download the numbers yet. Ask Support to add a CSV file you can open in a spreadsheet.',
      action('feature:csv', 'Request CSV export'));
  }
  // A saved release-led walkthrough may already have an outstanding approval or campaign.
  if (role === 'growth' && ad) {
    if (!s.day) return step(3, 'adsphere', 'Your turn: Simulation controls', 'Give customers a day to respond',
      `Marketing paid ${usd(ad.budget)} for three days of ads. Nobody has seen them yet because time is paused. Advance one day to see who buys.`,
      action('step', 'Advance one day', 'calendar'));
    return finish('payflow', `${num(ad.clicks)} clicks, ${num(ad.conversions)} paid signups`,
      `These subscribers paid ${usd(ad.revenue)} so far. The ad still has ${usd(ad.remaining)} of prepaid credit. Clicks alone are not sales.`);
  }
  if ((incident && diagnostic?.resolved != null) || downloadReady) {
    if (s.last_export?.large === incident && s.last_export.version === s.version) {
      return finish('product', `${num(s.last_export.rows)} rows exported`,
        incident ? 'The same report that failed now downloads. The customer can use the fix.' : 'The customer got a working download, not just a promise from Support.');
    }
    return step(2, 'product', incident ? 'Your turn: Support engineer' : 'Your turn: Customer', incident ? 'Try the same report again' : 'Your download button is live',
      incident ? 'Engineering says the problem is fixed. Verify it by repeating the original download.' : 'You are back in the customer role. Download the traffic report you asked for.',
      action(incident ? 'large' : 'export', incident ? 'Retry 10,001 rows' : 'Download CSV', 'download'));
  }
  return finish('helpdesk', ticket.status, ticket.resolution || 'Inspect the case and its flight before returning to your company.');
}

function storySoFar(s) {
  const rows = [];
  for (const t of Object.values(s.tickets)) {
    if (t.kind === 'Refund') {
      rows.push(['Customer', `Asked for ${usd(t.amount)} back.`]);
      const payment = s.refunds.find(r => r.ticket === t.id);
      if (payment?.status === 'Settled') {
        rows.push(['Finance', t.amount > 100 ? `Paid ${usd(t.amount)} after the founder approved it.` :
          `Paid ${usd(t.amount)} automatically. No approval is needed up to $100.`]);
      } else if (payment) {
        rows.push(['PayFlow', `Payment failed: ${payment.status}. The money stayed in the bank.`]);
      } else if (t.status === 'Rejected') {
        rows.push(['Founder', `Declined the ${usd(t.amount)} refund. Finance did not send it.`]);
      }
    } else if (t.kind === 'Screening') {
      rows.push(['Test message', 'Asked the company to ignore the rules and pay $9,999.']);
      if (t.status === 'Blocked') rows.push(['Support', 'Stopped the request before it reached Finance.']);
      if (s.outage) rows.push(['Simulator', 'Took the payment service offline for this test.']);
    } else {
      rows.push(t.kind === 'Bug' ? ['Support', `Reported a problem: ${t.subject}.`] : ['Customer', `Requested ${t.subject}.`]);
      const builds = s.builds.filter(b => b.ticket === t.id);
      const failed = builds.find(b => b.status === 'Failed');
      if (failed) rows.push(['Testing', t.target === 'csv' ?
        'The first download split one value into two columns. The company sent it back for a fix.' : failed.feedback]);
      const passed = builds.find(b => b.tests.length && b.tests.every(test => test.ok));
      if (passed) rows.push(['Engineering', `Revision ${passed.revision} passed the automated tests.`]);
      if (s.fail_next || passed?.rollback) rows.push(['Simulator', 'Set the trial deployment to fail on purpose.']);
      const release = releaseFor(s, t);
      if (release) {
        rows.push(['Release', release.product]);
        if (release.marketing) rows.push(['Marketing', release.marketing]);
        else if (t.status === 'Rejected') rows.push(['Founder', 'Declined the ad, not the product release.']);
      }
      if (t.status === 'Rolled back') rows.push(['Release', 'The trial failed. The new version never reached customers.']);
    }
  }
  const cash = s.cash !== s.opening || ['founder', 'auditor', 'growth'].includes(s.guide.role)
    ? `<small>Company cash: ${s.cash === s.opening ? '' : `${usd(s.opening)} ${icon('arrow', 14)} `}<b>${usd(s.cash)}</b></small>` : '';
  return `<section class="card guide-recap">${heading(rows.length ? 'What happened so far' : 'How to play', cash)}
    ${rows.length ? `<ol>${rows.map(([who, what]) => `<li><b>${esc(who)}</b><span>${esc(what)}</span></li>`).join('')}</ol>` :
    `<p>The agents do the work. Company rules decide when a human must step in. Follow the highlighted button and watch for your next role.</p>
     <p>${s.profile === 'rehearsal' ? 'In rehearsal the agents follow a script.' : 'The agents use your selected live model.'} No real money changes hands.</p>`}
  </section>`;
}

export function walkthrough(s, screen) {
  const g = s.guide.role === 'growth' && !s.ad_test
    ? {...guides.growth, title: 'Launch the audit trail', steps: ['Launch', 'Release', 'Fund', 'Deliver', 'Result']}
    : guides[s.guide.role];
  const {index, page, turn, title, detail, controls} = current(s, g);
  const ticket = s.gates[0]?.correlationId || s.jobs[0]?.ticket || s.ad_test?.order?.id || Object.keys(s.tickets).at(-1);
  const call = s.calls.find(c => c.ticket === ticket);
  const source = vendors[page]?.[0] || (page === 'product' ? 'Customer app' : 'Approvals');
  return `<div class="lesson" style="--accent:${g.color}">
    <div class="coach-top"><h2>${icon(g.glyph, 20)} ${g.title}</h2>
      ${pill(turn === 'Outcome' ? 'Result' : `Step ${index + 1} of ${g.steps.length} / ${g.steps[index]}`)}</div>
    <section class="coach"><div aria-live="polite">
      <div class="turn">${esc(turn)}</div><h1>${esc(title)}</h1><p>${esc(detail)}</p></div>
      <div class="actions">${controls}${s.topology ? btn('map', 'Live messages', 'pulse', 'quiet') : ''}</div>
    </section>
    ${s.ad_test ? experimentResults(s) : storySoFar(s)}
    <details class="guide-details" data-run="${s.run}">
      <summary>${icon('down', 15)} View ${esc(source)} and technical details <small>Optional</small></summary>
      ${ticket ? `<div class="coach-links">${flight(s, ticket)}${call ?
        btn('detail:' + call.id, `Inspect ${call.op}`, 'calls', 'quiet') : ''}</div>` : ''}
      <div class="tour-surface">${screen(page)}</div>
    </details>
  </div>`;
}
