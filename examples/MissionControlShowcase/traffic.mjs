#!/usr/bin/env node
import { readFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';

const here = dirname(fileURLToPath(import.meta.url));

function parseArgs(argv) {
  const opts = {
    url: 'http://127.0.0.1:8080',
    rate: 30,
    concurrency: 24,
    duration: 0,
    deployOnly: false,
    skipDeploy: false,
    approveRatio: 0.25,
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--url') opts.url = argv[++i].replace(/\/$/, '');
    else if (a === '--rate') opts.rate = Math.max(1, Number(argv[++i]));
    else if (a === '--concurrency') opts.concurrency = Math.max(1, Number(argv[++i]));
    else if (a === '--duration') opts.duration = Math.max(0, Number(argv[++i]));
    else if (a === '--approve-ratio') opts.approveRatio = Math.max(0, Math.min(1, Number(argv[++i])));
    else if (a === '--deploy-only') opts.deployOnly = true;
    else if (a === '--skip-deploy') opts.skipDeploy = true;
    else if (a === '--help' || a === '-h') {
      console.log(`Usage: node traffic.mjs [options]
  --url <baseUrl>         Control Plane URL (default: http://127.0.0.1:8080)
  --rate <req/s>          Target requests per second (default: 30)
  --concurrency <n>       Max concurrent in-flight requests (default: 24)
  --duration <seconds>    Stop after N seconds; 0 = run until Ctrl+C (default: 0)
  --approve-ratio <0..1>  Fraction of pending approvals to auto-resolve periodically (default: 0.25)
  --deploy-only           Deploy the 3 showcase orgs and exit
  --skip-deploy           Skip org deployment and start sending traffic`);
      process.exit(0);
    }
  }
  return opts;
}

const ORGS = [
  { id: 'commerce-platform', file: 'commerce-platform.aorg' },
  { id: 'incident-response', file: 'incident-response.aorg' },
  { id: 'treasury-ops', file: 'treasury-ops.aorg' },
];

const REGIONS = ['us-west', 'us-east', 'eu-central', 'ap-south'];
const SERVICES = ['checkout-api', 'search-index', 'ledger-worker', 'auth-gateway', 'media-pipeline'];
const CORRIDORS = ['US-EU', 'US-UK', 'US-SG', 'EU-JP', 'US-CA'];

let seq = 0;

function pick(list) {
  return list[Math.floor(Math.random() * list.length)];
}

function nextRequest() {
  const n = ++seq;
  const r = Math.random();

  if (r < 0.45) {
    // CommercePlatform: orders (fast, compliance, director approval, or guard failure)
    const id = `ORD-${n}-${randomUUID().slice(0, 6)}`;
    const bad = Math.random() < 0.06;
    const amount = bad ? -10 : (Math.random() < 0.15 ? 6500 : Math.random() < 0.25 ? 1800 : 40 + Math.floor(Math.random() * 600));
    return {
      orgId: 'commerce-platform',
      target: 'IntakeGateway',
      msgType: 'OrderReceived',
      body: {
        correlationId: id,
        sender: 'Storefront',
        payload: { order_id: id, customer_id: `CUST-${100 + (n % 200)}`, amount_usd: amount, region: pick(REGIONS) },
      },
    };
  }
  if (r < 0.60) {
    // CommercePlatform: refunds (SupportAndBilling domain)
    const id = `RFD-${n}-${randomUUID().slice(0, 6)}`;
    const amount = Math.random() < 0.30 ? 750 : 25 + Math.floor(Math.random() * 350);
    return {
      orgId: 'commerce-platform',
      target: 'RefundIntakeActor',
      msgType: 'RefundRequested',
      body: {
        correlationId: id,
        sender: 'CustomerSupport',
        payload: { order_id: id, amount_usd: amount, reason: Math.random() < 0.5 ? 'damaged_item' : 'late_delivery' },
      },
    };
  }
  if (r < 0.82) {
    // IncidentResponse: alerts across Triage -> Remediation -> Postmortem
    const id = `INC-${n}-${randomUUID().slice(0, 6)}`;
    const bad = Math.random() < 0.05;
    const severity = bad ? 9 : 1 + Math.floor(Math.random() * 5);
    return {
      orgId: 'incident-response',
      target: 'AlertIngestor',
      msgType: 'AlertFired',
      body: {
        correlationId: id,
        sender: 'Monitoring',
        payload: { incident_id: id, service: pick(SERVICES), severity, summary: `High latency spike on ${pick(SERVICES)}` },
      },
    };
  }
  // TreasuryOps: wires across Origination -> Screening -> Settlement
  const id = `WIR-${n}-${randomUUID().slice(0, 6)}`;
  const bad = Math.random() < 0.05;
  const amount = bad ? 0 : (Math.random() < 0.25 ? 50000 : 1000 + Math.floor(Math.random() * 18000));
  return {
    orgId: 'treasury-ops',
    target: 'WireIntake',
    msgType: 'WireRequested',
    body: {
      correlationId: id,
      sender: 'TreasuryPortal',
      payload: { wire_id: id, account: `ACCT-${1000 + (n % 500)}`, amount_usd: amount, corridor: pick(CORRIDORS) },
    },
  };
}

const BINDINGS_BY_ORG = {
  'commerce-platform': `[server]
role_task_mode = "deferred"

[tools.PaymentGateway]
cost_usd_per_call = 0.02

[tools.WarehouseApi]
cost_usd_per_call = 0.005

[tools.NotificationApi]
cost_usd_per_call = 0.001

[tools.LedgerApi]
cost_usd_per_call = 0.002
`,
  'incident-response': `[server]
role_task_mode = "deferred"

[tools.ClusterOps]
cost_usd_per_call = 0.015

[tools.PagerApi]
cost_usd_per_call = 0.004

[tools.WikiApi]
cost_usd_per_call = 0.002
`,
  'treasury-ops': `[server]
role_task_mode = "deferred"

[tools.SwiftRail]
cost_usd_per_call = 0.05

[tools.SanctionsApi]
cost_usd_per_call = 0.01

[tools.TreasuryLedger]
cost_usd_per_call = 0.003
`,
};

async function deployOrgs(baseUrl) {
  for (const org of ORGS) {
    const source = await readFile(join(here, 'orgs', org.file), 'utf8');
    const bindingsToml = BINDINGS_BY_ORG[org.id] ?? '[server]\nrole_task_mode = "deferred"\n';
    const resp = await fetch(`${baseUrl}/v1/orgs/${org.id}/deploy`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ aorgSource: source, bindingsToml }),
    });
    if (resp.ok) {
      console.log(`Deployed ${org.id}`);
    } else if (resp.status === 409) {
      console.log(`Already deployed: ${org.id}`);
    } else {
      const text = await resp.text();
      throw new Error(`Failed to deploy ${org.id} (HTTP ${resp.status}): ${text}`);
    }
  }
}

async function resolveSomeApprovals(baseUrl, ratio) {
  if (ratio <= 0) return;
  try {
    const resp = await fetch(`${baseUrl}/v1/role-tasks/pending`);
    if (!resp.ok) return;
    const data = await resp.json();
    const pending = data.pending ?? [];
    for (const item of pending.slice(0, 10)) {
      if (Math.random() > ratio) continue;
      const orgId = item.orgId;
      const taskId = item.taskId;
      if (!orgId || !taskId) continue;
      await fetch(`${baseUrl}/v1/orgs/${encodeURIComponent(orgId)}/role-tasks/${encodeURIComponent(taskId)}/respond`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ response: { approved: Math.random() < 0.85 }, reason: 'showcase traffic auto-response' }),
      }).catch(() => {});
    }
  } catch {
    // ignore transient poll errors
  }
}

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  if (!opts.skipDeploy) {
    await deployOrgs(opts.url);
  }
  if (opts.deployOnly) {
    console.log(`Open Mission Control at ${opts.url}/mission`);
    return;
  }

  console.log(`Generating traffic -> ${opts.url} (rate=${opts.rate}/s, concurrency=${opts.concurrency}, duration=${opts.duration || '∞'}s)`);
  console.log(`Open Mission Control at ${opts.url}/mission`);

  let stopping = false;
  process.on('SIGINT', () => { stopping = true; });
  process.on('SIGTERM', () => { stopping = true; });

  let inFlight = 0, sent = 0, ok = 0, failed = 0, droppedBackpressure = 0;
  const latencies = [];
  const startMs = Date.now();
  const endMs = opts.duration > 0 ? startMs + opts.duration * 1000 : Infinity;

  async function fireOne() {
    if (inFlight >= opts.concurrency) {
      droppedBackpressure++;
      return;
    }
    const req = nextRequest();
    inFlight++;
    sent++;
    const t0 = performance.now();
    try {
      const resp = await fetch(`${opts.url}/v1/orgs/${req.orgId}/ingress/${req.target}/${req.msgType}`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(req.body),
        signal: AbortSignal.timeout(10_000),
      });
      latencies.push(performance.now() - t0);
      if (latencies.length > 500) latencies.shift();
      if (resp.ok) ok++;
      else failed++;
    } catch {
      failed++;
    } finally {
      inFlight--;
    }
  }

  const tickMs = 50;
  let budget = 0;
  const scheduler = setInterval(() => {
    if (stopping || Date.now() >= endMs) {
      clearInterval(scheduler);
      return;
    }
    budget += (opts.rate * tickMs) / 1000;
    const batch = Math.floor(budget);
    budget -= batch;
    for (let i = 0; i < batch; i++) void fireOne();
  }, tickMs);

  const approver = setInterval(() => {
    if (!stopping) void resolveSomeApprovals(opts.url, opts.approveRatio);
  }, 4000);

  const reporter = setInterval(async () => {
    const elapsed = Math.max(0.1, (Date.now() - startMs) / 1000);
    const sorted = [...latencies].sort((a, b) => a - b);
    const p95 = sorted.length ? sorted[Math.ceil(sorted.length * 0.95) - 1].toFixed(0) : '-';
    let serverEvents = '';
    try {
      const counts = await Promise.all(ORGS.map(async o => {
        const r = await fetch(`${opts.url}/v1/orgs/${o.id}/telemetry`);
        if (!r.ok) return `${o.id}:?`;
        const j = await r.json();
        const spend = j.totalCostUsd != null ? ` ($${j.totalCostUsd.toFixed(2)})` : '';
        return `${o.id}=${j.totalEvents}${spend}`;
      }));
      serverEvents = ` | server events: ${counts.join(', ')}`;
    } catch {}
    console.log(`[${elapsed.toFixed(0)}s] sent=${sent} ok=${ok} err=${failed} inflight=${inFlight} rate=${(ok / elapsed).toFixed(1)}/s p95=${p95}ms${droppedBackpressure ? ` throttled=${droppedBackpressure}` : ''}${serverEvents}`);
    if ((stopping || Date.now() >= endMs) && inFlight === 0) {
      clearInterval(reporter);
      clearInterval(approver);
      process.exit(0);
    }
  }, 2000);
}

main().catch(err => {
  console.error(err.message);
  process.exit(1);
});
