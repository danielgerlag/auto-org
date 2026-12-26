import { phase1 } from './phase1.cases.mjs';
import { connect, machine, owner } from './harness.mjs';

phase1('phase 1', {
  create: () => {
    const on = machine();
    return Object.assign(on, {
      agent: options => connect(on, options), person: () => owner(on), origin: () => `http://localhost:${on.endpoint().port}`, reset: () => on.run('owner', 'reset', '--yes'),
    });
  },
});
