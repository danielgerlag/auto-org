import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { assuranceMatrix, fragmentAdvice, matrixRows, outsideReasons } from '../../src/mission-control/assurance-matrix.js';

// Shared with AssuranceMatrixTests.Certificate_matrix_matches_the_shared_parity_fixture (.NET).
const cases = JSON.parse(await readFile(new URL('../fixtures/assurance-matrix/cases.json', import.meta.url), 'utf8'));

for (const fixture of cases) {
  test(`certificate matrix matches the .NET classifier: ${fixture.name}`, () => {
    const actual = assuranceMatrix(fixture.certificate).map(r => ({ property: r.property, level: r.level, ...(r.reasonKind ? { reasonKind: r.reasonKind } : {}) }));
    const byProperty = rows => [...rows].sort((a, b) => a.property.localeCompare(b.property));
    assert.deepEqual(byProperty(actual), byProperty(fixture.expected));
  });
}

test('host-supplied rows win and PascalCase rows are normalized', () => {
  const rows = matrixRows({
    assuranceMatrix: [{ Property: 'V.P', Level: 'bounded-exhaustive', ReasonKind: 'not-run', Engines: ['bfs'] }],
    certificate: cases[0].certificate,
  });
  assert.equal(rows.length, 1);
  assert.deepEqual([rows[0].property, rows[0].level, rows[0].reasonKind, rows[0].engines], ['V.P', 'bounded-exhaustive', 'not-run', ['bfs']]);
});

test('fragment reasons map to generic fixes and unknown statuses degrade', () => {
  assert.deepEqual(outsideReasons('x; outside the fuzz-validated fragment: enums; state field A.h has type Hash'),
    ['enums', 'state field A.h has type Hash']);
  assert.equal(fragmentAdvice('state field A.h has type Hash').kind, 'state-field-type');
  assert.equal(fragmentAdvice('something new').kind, 'fragment');
  const [row] = assuranceMatrix({
    bounds: [{ verify: 'V', invariants: ['P'] }],
    engines: [{ name: 'induction', completed: true, detail: '' }],
    properties: [{ verify: 'V', name: 'P', kind: 'inductive_invariant', result: 'skipped', engine: 'induction', scope: 'unbounded',
      inductionStatus: 'SomeFutureStatus', detail: 'Found later. More.' }],
  });
  assert.equal(row.level, 'unproven');
  assert.equal(row.reason, 'induction: some future status (Found later)');
  assert.match(row.fix, /aorg verify/);
});

test('locally reachable rows point at the suggested sender bound', () => {
  const [row] = assuranceMatrix({
    bounds: [{ verify: 'V', invariants: ['P'] }],
    engines: [{ name: 'bfs', completed: true }, { name: 'induction', completed: true, detail: '' }],
    properties: [
      { verify: 'V', name: 'P', kind: 'invariant', result: 'proved', engine: 'bfs' },
      { verify: 'V', name: 'P', kind: 'inductive_invariant', result: 'skipped', engine: 'induction', scope: 'unbounded',
        inductionStatus: 'LocallyReachable', detail: 'Locally reachable: A reaches it. If Bank must never send it, guard its `emit Open` so every payload satisfies `amount >= 0`; the inferred sender contract then rules this trace out.' },
    ],
  });
  assert.equal(row.level, 'bounded-exhaustive');
  assert.match(row.reason, /^induction: locally reachable/);
  assert.match(row.fix, /Bank's `emit Open`.*`amount >= 0`/);
});

test('contract violations are not described as traces from the initial state', () => {
  const [row] = assuranceMatrix({
    engines: [{ name: 'induction', completed: true, detail: '' }],
    properties: [{ verify: '', name: 'D.G', kind: 'guarantee', result: 'violated', engine: 'induction', scope: 'unbounded', inductionStatus: 'Violated' }],
  });
  assert.equal(row.level, 'violated');
  assert.equal(row.reasonKind, 'violated-obligation');
});

test('fuzz-validated effects classify as unbounded-validated and unvalidated effects use cone reasons', () => {
  const rows = assuranceMatrix({
    engines: [
      { name: 'bfs', completed: true },
      { name: 'induction', completed: true, detail: 'x; outside the fuzz-validated fragment: state field Gate.seen has type Set<Int>' },
    ],
    properties: [
      { verify: 'V', name: 'Matches', kind: 'effect', result: 'proved', engine: 'bfs', scope: 'bounded' },
      { verify: 'V', name: 'Matches', kind: 'effect', result: 'proved', engine: 'induction', scope: 'unbounded', fuzzValidated: true, inductionStatus: 'Proved' },
      { verify: 'V', name: 'Once', kind: 'effect', result: 'proved', engine: 'bfs', scope: 'bounded' },
      { verify: 'V', name: 'Once', kind: 'effect', result: 'proved', engine: 'induction', scope: 'unbounded', fuzzValidated: false, inductionStatus: 'Proved' },
    ],
  });
  const byName = Object.fromEntries(rows.map(r => [r.property, r]));
  assert.equal(byName['V.Matches'].level, 'unbounded-validated');
  assert.equal(byName['V.Matches'].reasonKind, undefined);
  assert.equal(byName['V.Once'].level, 'unbounded-not-counted');
  assert.equal(byName['V.Once'].reasonKind, 'state-field-type');
  assert.equal(fragmentAdvice('irreversible effect contracts').kind, 'effect-contract');
  assert.equal(fragmentAdvice('effect_hash').kind, 'effect-hash');
});
