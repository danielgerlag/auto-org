import assert from 'node:assert/strict';
import test from 'node:test';
import { mapLinks } from '../../src/mission-control/map-links.js';

class Element {
  children = [];
  style = {};
  classList = { toggle() {} };
  constructor(tag) { this.tag = tag; }
  append(child) { this.children.push(child); child.parent = this; }
  remove() { this.parent.children = this.parent.children.filter(child => child !== this); }
  setAttribute(name, value) { this[name] = String(value); }
}

function mount(t) {
  const board = new Element('div');
  const cards = Array.from({ length: 6 }, () => new Element('button'));
  cards.forEach(card => board.append(card));
  const links = cards.flatMap((_, from) => cards.slice(0, from).map((_, to) =>
    ({ from, to, edges: [{ observed: false }] })));
  links[1].edges.push({ observed: false });
  const controller = new AbortController();
  let resize, disconnected = false;
  globalThis.document = { createElementNS: (_, tag) => new Element(tag) };
  globalThis.ResizeObserver = class {
    constructor(callback) { resize = callback; }
    observe() {}
    disconnect() { disconnected = true; }
  };
  t.after(() => { delete globalThis.document; delete globalThis.ResizeObserver; });
  const api = mapLinks(board, cards, links, controller.signal);
  const paths = board.children.at(-1).children.filter(child => child.tag === 'path');
  assert.equal(paths.length, links.length);
  return { api, cards, links, paths, controller, resize, disposed() {
    assert.ok(disconnected);
    assert.deepEqual(board.children, cards);
  } };
}

test('observations update dashes without measuring cards; abort releases the overlay', t => {
  const { api, cards, paths, links, controller, disposed } = mount(t);
  Object.defineProperty(cards[0], 'offsetTop', { get() { assert.fail('unexpected layout'); } });
  assert.ok(+paths[1]['stroke-width'] > +paths[0]['stroke-width']);
  links[1].edges[1].observed = true;
  api.refresh();
  assert.notEqual(paths[1]['stroke-dasharray'], 'none');
  assert.equal(paths[0]['stroke-dasharray'], 'none');
  links[1].edges[1].observed = false;
  api.refresh();
  assert.equal(paths[1]['stroke-dasharray'], 'none');
  controller.abort();
  disposed();
});

test('every pair stays clear of unrelated cards as the grid reflows', t => {
  const { api, cards, paths, links, resize, disposed } = mount(t);
  for (const columns of [3, 2, 1]) {
    cards.forEach((card, i) => Object.assign(card, {
      offsetLeft: 16 + i % columns * 130, offsetTop: 16 + Math.floor(i / columns) * 90,
      offsetWidth: 100, offsetHeight: 60,
    }));
    resize();
    paths.forEach(({ d }, i) => {
      const { from, to } = links[i];
      let x, y;
      for (const [, cmd, a, b] of d.matchAll(/([MLHV])([\d.]+)(?:,([\d.]+))?/g)) {
        const nx = cmd === 'V' ? x : +a, ny = cmd === 'H' ? y : cmd === 'V' ? +a : +b;
        if (cmd !== 'M') cards.forEach(({ offsetLeft: left, offsetTop: top }, j) => {
          if (j === from || j === to) return;
          assert.ok(Math.max(x, nx) < left || Math.min(x, nx) > left + 100 ||
            Math.max(y, ny) < top || Math.min(y, ny) > top + 60, `${d} touches card ${j}`);
        });
        x = nx;
        y = ny;
      }
      assert.equal(x, cards[from].offsetLeft + 50);
      assert.equal(y, cards[from].offsetTop + 30);
    });
  }
  api.dispose();
  disposed();
});
