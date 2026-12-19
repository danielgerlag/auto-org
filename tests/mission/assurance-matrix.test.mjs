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
      inductionStatus: 'LocallyReachable', detail: 'Found locally. More.' }],
  });
  assert.equal(row.level, 'unproven');
  assert.equal(row.reason, 'induction: locally reachable (Found locally)');
  assert.match(row.fix, /aorg verify/);
});
