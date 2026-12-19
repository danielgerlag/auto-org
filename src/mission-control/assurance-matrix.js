// Assurance matrix: the strongest evidence for each declared property in a proof certificate, with the main reason it
// is not stronger and a generic fix. Mirrors AssuranceMatrix in src/core/AutoOrg.Verify/AssuranceMatrix.cs; .NET hosts
// send their rows as `attestation.assuranceMatrix`, and this port covers raw certificates (Python hosts, local bundles).

export const levels = {
  'unbounded-validated': 'Unbounded · validated',
  'unbounded-not-counted': 'Unbounded · not counted',
  'bounded-exhaustive': 'Bounded · exhaustive',
  vacuous: 'Vacuous',
  inconclusive: 'Inconclusive',
  unproven: 'Unproven',
  'bounded-only': 'Bounded only',
  unsupported: 'Unsupported',
  'not-checked': 'Not checked',
  violated: 'Violated',
};

const fragmentRules = [
  ['conservation', /^conservation claims$/,
    'Conservation proofs never count, and their claims exclude the whole spec; keep them in a separate spec if other proofs must count.'],
  ['no-actors', /^0 actors/, 'Declare at least one actor.'],
  ['enum', /^enums$/, 'Model the value as Str constrained by `require x in {...}`, or accept bounded assurance for this spec.'],
  ['effect-contract', /^irreversible effect contracts$/,
    "An effect contract on an actor this proof depends on keeps it out of the fragment; keep effect contracts off the proof's cone of influence (or in a separate spec)."],
  ['effect-hash', /^effect_hash$/, 'Avoid effect_hash() in the actors, decisions and externs this proof depends on, or accept bounded assurance.'],
  ['decision-policy', /^decision \S+ uses /, 'Use a first, unique, utility, collect or protocol hit policy.'],
  ['message-field-type', /^message field \S+ has type /,
    'Use a scalar field type (Id, Int, Float, Double, Decimal, Int64, Bool, Str or Hash), for example a Str reference instead of a file or list.'],
  ['state-field-type', /^state field \S+ has type /,
    'Use Int, Float, Double, Bool, Str, Set<Str> or Set<Role> state, for example Str for a hash.'],
  ['overlapping-handlers', /has overlapping handlers/, 'Merge the handlers or give each a distinct `from` sender.'],
  ['handler-kind', /has a `\w+` handler/, 'Use message, timer or reminder handlers.'],
  ['wildcard-sender', /accepts messages from/, "List explicit senders in the handler's `from` clause."],
  ['statement', /uses `\w+` statements/,
    'Use the fuzzed statements (require, assignment, if, emit, decide, judge, extern, call, timers, reminders), or accept bounded assurance.'],
];
const otherFix = 'See the fuzz-validated fragment in docs/verification/unbounded-proofs.md.';

// Certificates do not list enum names; with an `enums` exclusion, a field of a non-builtin type is enum-typed.
const builtinType = /^(Id|Int|Int64|Float|Double|Decimal|Bool|Str|Hash|File|Role|Json)$|[<?]/;

export function fragmentAdvice(reason, enums = false) {
  const field = /^(?:message|state) field \S+ has type (\S+)$/.exec(reason);
  if (enums && field && !builtinType.test(field[1])) return { kind: 'enum', fix: fragmentRules.find(([kind]) => kind === 'enum')[2] };
  const rule = fragmentRules.find(([, pattern]) => pattern.test(reason));
  return rule ? { kind: rule[0], fix: rule[2] } : { kind: 'fragment', fix: otherFix };
}

export function statusLabel(status) {
  if (!status) return 'no result';
  if (status === 'NotInductive') return 'not inductive';
  if (status === 'ProvedWithLemmas') return 'proved with lemmas';
  if (status === 'LocallyReachable') return 'locally reachable';
  return status.replace(/(?<=[a-z])(?=[A-Z])/g, ' ').toLowerCase();
}

const senderBound = /If (\S+) must never send it, guard its `emit (\w+)` so every payload satisfies `([^`]+)`/;

export function statusFix(status, kind, detail) {
  if (status === 'LocallyReachable') {
    const m = senderBound.exec(str(detail));
    return m
      ? `Guard ${m[1]}'s \`emit ${m[2]}\` so every payload satisfies the suggested sender bound \`${m[3]}\`; the inferred sender contract then excludes this trace. If the sender can send it, fix the handler.`
      : "Constrain the sender's emit (see the suggested sender contract) or confirm the producer trace with `aorg verify`.";
  }
  if (status === 'Unsupported' && kind === 'conservation') return 'Use the supported conservation fragment; BFS cannot discharge this claim.';
  if (status === 'NotInductive' && kind === 'conservation') return 'Check fresh-key defaults, consumed amounts and committed outbox entries. This is not a reachable trace.';
  if (status === 'Unknown' && kind === 'ranked_response') return 'Check the solver and look for a world input that opens the response and queues the progress message.';
  if (status === 'NotInductive' && kind === 'ranked_response') return 'Check the local invariants, same-key delivery and rank on every pending path.';
  return {
    Unsupported: 'Use supported constructs for induction or rely only on the bounded check.',
    Unknown: 'Check solver diagnostics and retry `aorg prove` with a larger --timeout-ms.',
    NotInductive: 'Strengthen the invariant or increase --depth to search for a reachable violation.',
    Undischarged: "Check the producing domains' guarantees and the assumptions they must establish.",
    Violated: 'Inspect the counterexample and correct the invariant or handler.',
    Unavailable: 'Configure AORG_SMT_SOLVER with Z3 or cvc5, then rerun `aorg prove`.',
  }[status] ?? 'Run `aorg prove` for obligation diagnostics.';
}

const boundedKindFix = {
  'unranked response': 'Add `decreases <field> under fair_delivery <Msg>` for an unbounded ranked-response proof.',
  'liveness (`eventually`)': 'Restate it as a ranked response (`whenever ... eventually ... decreases ...`) for an unbounded proof.',
  'correlation-scoped global invariant': 'Per-actor invariants (`forall x in Actor: ...`) can be proved unboundedly.',
};

const str = value => typeof value === 'string' ? value : '';
const list = value => Array.isArray(value) ? value : [];

export function outsideReasons(detail) {
  const marker = 'outside the fuzz-validated fragment: ';
  const at = str(detail).indexOf(marker);
  return at < 0 ? [] : str(detail).slice(at + marker.length).split('; ').filter(Boolean);
}

function inductionReason(attempt) {
  const label = statusLabel(attempt.inductionStatus);
  if (attempt.inductionStatus === 'NotInductive') return `induction: ${label} (counterexample to induction)`;
  if (attempt.inductionStatus === 'LocallyReachable') return `induction: ${label} (the actor's own turns reach a violation; no sender trace reproduces it)`;
  const detail = str(attempt.detail).trim();
  if (!detail) return `induction: ${label}`;
  const stop = detail.indexOf('. ');
  return `induction: ${label} (${stop > 0 ? detail.slice(0, stop) : detail.replace(/\.+$/, '')})`;
}

// Declared properties recoverable from a certificate: bounds records list each block's clauses; effects, conservation
// and domain contracts appear as results.
function declare(cert, induction) {
  const out = new Map();
  const boundedOnly = new Set(list(induction?.boundedOnly).map(entry => str(entry).split(':')[0]));
  const add = (verify, name, kind, extra = {}) => {
    const property = verify ? `${verify}.${name}` : name;
    if (!out.has(property)) out.set(property, { verify, name, kind, property, unbounded: true, boundedOnly: null, ...extra });
  };
  for (const b of list(cert.bounds)) {
    for (const name of list(b.invariants)) {
      const global = list(induction?.boundedOnly).some(e => str(e).startsWith(`${b.verify}.${name}: correlation-scoped`));
      add(b.verify, name, 'invariant', global ? { unbounded: false, boundedOnly: 'correlation-scoped global invariant' } : {});
    }
    for (const name of list(b.temporals)) add(b.verify, name, 'temporal', { unbounded: false, boundedOnly: 'liveness (`eventually`)' });
    for (const name of list(b.responses)) {
      const ranked = list(cert.properties).some(p => p?.kind === 'ranked_response' && p.verify === b.verify && p.name === name);
      const unranked = !ranked && (!induction || boundedOnly.has(`${b.verify}.${name}`));
      add(b.verify, name, 'response', unranked ? { unbounded: false, boundedOnly: 'unranked response' } : {});
    }
    for (const name of list(b.precedences)) add(b.verify, name, 'precedence', { unbounded: false, boundedOnly: 'message precedence' });
  }
  for (const p of list(cert.properties)) {
    if (!p || p.kind === 'decision') continue;
    if (p.kind === 'effect' && p.verify) add(p.verify, p.name, 'effect');
    else if (p.kind === 'conservation') add(p.verify, p.name, 'conservation');
    else if (!p.verify && (p.kind === 'guarantee' || p.kind === 'assumption')) add('', p.name, p.kind);
    else if (p.kind === 'inductive_invariant' && p.verify) add(p.verify, p.name, 'invariant');
  }
  return [...out.values()];
}

const isUnbounded = p => p.scope === 'unbounded';
const isValidated = p => !['ranked_response', 'conservation'].includes(p.kind) && isUnbounded(p)
  && p.fuzzValidated === true && p.result === 'proved';

function assumptions(d, matched) {
  const out = [];
  if (matched.some(p => !isUnbounded(p))) out.push(`declared bounds of verify ${d.verify}`);
  for (const p of matched.filter(isUnbounded)) {
    out.push(p.kind === 'ranked_response' ? `reliable per-key fair_delivery ${p.ranking?.fairDelivery}`
      : p.kind === 'conservation' ? 'fresh keys, enforced ingress, reliable logical delivery'
        : p.kind === 'assumption' ? "peer domains' proven guarantees"
          : 'every key, typed payload and interleaving');
  }
  return [...new Set(out)];
}

function notCounted(proof, outside) {
  if (proof.kind === 'ranked_response') return { reason: `conditional on reliable per-key fair_delivery ${proof.ranking?.fairDelivery}`,
    kind: 'conditional', fix: 'Ranked responses never count toward strict_formal; the bounded response check is the counted evidence.' };
  if (proof.kind === 'conservation') return { reason: 'conditional on fresh keys, enforced ingress and reliable logical delivery',
    kind: 'conditional', fix: 'Conservation proofs never count toward strict_formal; they hold under their stated delivery assumptions.' };
  if (proof.kind === 'effect') return { reason: 'effect obligations are outside the fuzz-validated fragment', kind: 'effect-contract',
    fix: 'Effect proofs never count toward strict_formal; the bounded effect check is the counted evidence.' };
  if (proof.fuzzValidated == null) return { reason: 'fuzz-fragment coverage not recorded', kind: 'fragment-unknown',
    fix: 'Rebuild the evidence with the current verifier.' };
  if (!outside.length) return { reason: 'outside the fuzz-validated fragment', kind: 'fragment', fix: otherFix };
  // Certificates record the union of every obligation's cone exclusions. Without the law IR this port cannot tell
  // which belong to this property, so it prefers specific reasons, then declaration order.
  const top = outside.map((r, i) => [r, i]).sort((a, b) => (b[0].includes('.') - a[0].includes('.')) || a[1] - b[1])[0][0];
  const advice = fragmentAdvice(top, outside.includes('enums'));
  return { reason: top, kind: advice.kind, fix: advice.fix, others: outside.length - 1 };
}

function classify(d, matched, run) {
  const engines = [...new Set(matched.map(p => p.engine))];
  const row = (level, reason, kind, fix) => ({ property: d.property, kind: d.kind, level, engines, assumptions: assumptions(d, matched),
    ...(reason ? { reason, reasonKind: kind, fix } : {}) });
  const violated = matched.find(p => p.result === 'violated');
  if (violated) return isUnbounded(violated) && violated.kind === 'inductive_invariant'
    ? row('violated', 'induction found a trace from the initial state that violates it', 'violated',
      'Inspect the trace (`aorg viz <spec> --prove` animates it), then fix the handler or the property.')
    : isUnbounded(violated)
      // Contract and effect checks start from any invariant-satisfying pre-state or an unconstrained emitter.
      ? row('violated', 'induction: a single turn can break it, but no trace from the initial state was shown', 'violated-obligation',
        "Inspect the obligation's counterexample in `aorg prove`, then constrain the emitter, strengthen its invariants or fix the contract.")
      : row('violated', 'bounded model checking found a counterexample', 'violated',
      'Inspect the counterexample (`aorg viz <spec>` animates it), then fix the handler or the property.');
  const unbounded = matched.filter(isUnbounded);
  const proofs = unbounded.filter(p => p.result === 'proved');
  const proof = proofs.find(isValidated) ?? proofs[0];
  if (proof) {
    const hint = proof.inductionStatus === 'ProvedWithLemmas'
      ? 'Relies on solver-checked lemmas; `aorg prove --apply` declares them so the proof is self-contained.' : undefined;
    if (isValidated(proof)) return { ...row('unbounded-validated'), ...(hint ? { hint } : {}) };
    const n = notCounted(proof, run.outside);
    return { ...row('unbounded-not-counted', n.reason, n.kind, n.fix), ...(n.others ? { otherReasons: n.others } : {}), ...(hint ? { hint } : {}) };
  }
  const attempt = unbounded[0];
  const finite = matched.find(p => !isUnbounded(p));
  const hasBoundedCheck = !['conservation', 'guarantee', 'assumption'].includes(d.kind);
  const weakness = () => {
    if (attempt) return [inductionReason(attempt), 'induction-status', statusFix(attempt.inductionStatus, attempt.kind, attempt.detail)];
    if (d.boundedOnly) return [`${d.boundedOnly} is checked by bounded model checking only`, 'bounded-kind', boundedKindFix[d.boundedOnly]];
    if (d.unbounded && !run.induction) return ['no unbounded proof in this run', 'not-run',
      'Run `aorg prove` (or `aorg verify --backend induction`) for an unbounded proof.'];
    return [];
  };
  if (finite?.result === 'proved') return row('bounded-exhaustive', ...weakness());
  if (finite?.result === 'vacuous') return row('vacuous', finite.detail ?? 'never triggered in the bounded model', 'vacuous',
    'Check the trigger, world inputs and bounds so the property is exercised.');
  if (finite?.result === 'skipped') return row('inconclusive', finite.detail ?? 'bounded exploration stopped before a verdict', 'inconclusive',
    'Raise MaxStates or reduce the bounds, then rerun `aorg verify`.');
  if (attempt) {
    const level = attempt.inductionStatus === 'Unsupported' ? 'unsupported' : 'unproven';
    const fix = statusFix(attempt.inductionStatus, attempt.kind, attempt.detail) + (run.bounded || !hasBoundedCheck ? '' : ' Run `aorg verify` for bounded evidence.');
    return row(level, inductionReason(attempt), 'induction-status', fix);
  }
  if (d.boundedOnly && !run.bounded) return row('bounded-only', `${d.boundedOnly} is checked by bounded model checking only`, 'bounded-kind',
    `Run \`aorg verify\` for its finite result. ${boundedKindFix[d.boundedOnly] ?? ''}`.trim());
  const missing = [];
  if (!run.bounded && hasBoundedCheck) missing.push('`aorg verify`');
  if (!run.induction && d.unbounded) missing.push('`aorg prove`');
  return row('not-checked', 'no result in this run', 'not-run', missing.length ? `Run ${missing.join(' or ')}.` : 'Check the verifier diagnostics.');
}

/** Rows for a proof certificate (camelCase JSON, as sealed in an OrgBundle attestation). */
export function assuranceMatrix(cert) {
  if (!cert || typeof cert !== 'object') return [];
  const engines = list(cert.engines).filter(Boolean);
  const induction = engines.find(e => e.name === 'induction');
  const run = {
    bounded: engines.some(e => e.name === 'bfs' && e.completed),
    induction: induction?.completed === true,
    outside: outsideReasons(induction?.detail),
  };
  const props = list(cert.properties).filter(p => p && typeof p === 'object');
  return declare(cert, induction).map(d => classify(d,
    props.filter(p => (p.verify === d.verify && p.name === d.name) || (!p.verify && p.name === d.property)), run));
}

/** Normalizes rows from either a .NET host (PascalCase or camelCase) or this port. */
export function matrixRows(attestation) {
  const supplied = list(attestation?.assuranceMatrix);
  if (supplied.length) return supplied.map(r => ({
    property: r.property ?? r.Property, kind: r.kind ?? r.Kind, level: r.level ?? r.Level,
    engines: r.engines ?? r.Engines ?? [], assumptions: r.assumptions ?? r.Assumptions ?? [],
    reason: r.reason ?? r.Reason, reasonKind: r.reasonKind ?? r.ReasonKind, fix: r.fix ?? r.Fix,
    otherReasons: r.otherReasons ?? r.OtherReasons, hint: r.hint ?? r.Hint,
  }));
  return assuranceMatrix(attestation?.certificate);
}
