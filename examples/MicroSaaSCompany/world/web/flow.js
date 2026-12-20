import { esc, time } from './components.js';
import { icon } from './icons.js';

const root = document.querySelector('#live-flow');
const people = new Set(['role', 'external']);
const core = new Set([...people, 'actor', 'agent']);
const message = p => ['external', 'message', 'governance'].includes(p.category);
const readable = id => id.replace(/(Actor|Agent)$/, '').replace(/([a-z])([A-Z])/g, '$1 $2');
const label = p => p.label.replace(/ \([a-f0-9]{10,}\)$/i, '');

let run, topology, feed, selected, timer, includeTools = false;

// Stable lanes keep the team in place while requests, replies and human
// decisions light up. Only the optional service lane follows recent calls.
function diagram(packets, current) {
  const nodes = topology.nodes;
  const actors = nodes.filter(n => n.kind === 'actor');
  const links = topology.edges.filter(e => message(e) &&
    (e.category !== 'governance' || nodes.some(n => n.id === e.source && n.kind === 'role')));
  const rank = n => {
    const i = actors.findIndex(a => links.some(e => e.source === n.id && e.target === a.id));
    return i < 0 ? actors.length : i;
  };
  const lanes = [
    ['People & inputs', nodes.filter(n => people.has(n.kind)).sort((a, b) => rank(a) - rank(b))],
    ['Actors', actors],
    ['Agents', nodes.filter(n => n.kind === 'agent')],
  ];
  if (includeTools) {
    const resources = new Map(nodes.filter(n => !core.has(n.kind)).map(n => [n.id, n]));
    const ids = new Set(packets.slice().reverse().flatMap(p => [p.from, p.to]));
    const active = [...ids].map(id => resources.get(id)).filter(Boolean).slice(0, 6);
    if (active.length) lanes.push(['Recent services', active.reverse()]);
  }

  const positions = new Map();
  const width = 148, pitch = 204, row = 56;
  const cards = lanes.map(([title, members], column) => {
    const x = 12 + column * pitch;
    return `<text class="lane-label" x="${x}" y="15">${title}</text>` + members.map((n, index) => {
      const y = 48 + index * row;
      positions.set(n.id, {x, y});
      const hot = current && (n.id === current.from || n.id === current.to);
      const touched = packets.some(p => p.from === n.id || p.to === n.id);
      return `<g class="principal ${hot ? 'hot' : touched ? 'seen' : ''}" data-kind="${esc(n.kind)}" data-node="${esc(n.id)}"
          transform="translate(${x} ${y})"><title>${esc(n.id)} / ${esc(n.kind)}</title>
        <rect y="-21" width="${width}" height="42" rx="9"/>
        <circle cx="12" cy="-8" r="3"/><text class="kind" x="20" y="-4">${esc(n.kind.toUpperCase())}</text>
        <text x="10" y="12">${esc(readable(n.label))}</text></g>`;
    }).join('');
  }).join('');

  function path(from, to) {
    const a = positions.get(from), b = positions.get(to);
    if (!a || !b) return '';
    if (a.x === b.x) {
      const x = a.x + width, bow = Math.abs(a.y - b.y) > row ? 57 : 31;
      return `M${x} ${a.y} C${x + bow} ${a.y} ${x + bow} ${b.y} ${x} ${b.y}`;
    }
    const forward = a.x < b.x;
    const start = a.x + (forward ? width : 0), end = b.x + (forward ? 0 : width);
    const mid = (start + end) / 2;
    if (Math.abs(a.x - b.x) > pitch) {
      const offset = forward ? 27 : -27;
      const gap = Math.min(a.y, b.y) + row / 2;
      return `M${start} ${a.y} h${offset} V${gap} H${end - offset} V${b.y} H${end}`;
    }
    return `M${start} ${a.y} C${mid} ${a.y} ${mid} ${b.y} ${end} ${b.y}`;
  }

  const routes = new Map();
  function route(from, to, kind) {
    const d = path(from, to);
    if (d) routes.set(d, `<path class="edge ${kind}" d="${d}" marker-end="url(#tip-${kind})"/>`);
  }
  for (const e of links) route(e.source, e.target, 'possible');
  for (const p of packets) route(p.from, p.to, 'observed');
  const highlighted = current && path(current.from, current.to);
  if (highlighted) routes.delete(highlighted);
  const moving = highlighted && matchMedia('(prefers-reduced-motion: no-preference)').matches;
  return `<svg class="team-map" viewBox="0 0 ${pitch * (lanes.length - 1) + width + 24} ${Math.max(...lanes.map(l => l[1].length)) * row + 25}"
      role="img" aria-label="Company routes and observed messages">
    <defs>${['possible', 'observed', 'current'].map(kind =>
      `<marker id="tip-${kind}" viewBox="0 0 8 8" refX="8" refY="4" markerWidth="6" markerHeight="6" orient="auto">
       <path class="tip ${kind}" d="M0 0L8 4L0 8Z"/></marker>`).join('')}</defs>
    ${[...routes.values()].join('')}${cards}
    ${highlighted ? `<path class="edge current" marker-end="url(#tip-current)" d="${highlighted}"/>` : ''}
    ${moving ? `<circle class="pulse" r="4"><animateMotion path="${highlighted}" dur=".6s" fill="freeze"/></circle>` : ''}
  </svg>`;
}

function stop() {
  clearInterval(timer);
  timer = null;
  selected = null;
}

function visible() {
  return feed.packets.filter(p => includeTools || message(p));
}

function draw() {
  const packets = visible();
  const current = selected || packets.at(-1);
  const trace = current ? packets.filter(p => p.ticket === current.ticket && p.id <= current.id) : [];
  const scrollTop = root.querySelector('.message-list')?.scrollTop || 0;
  const mode = !feed.connected ? 'Reconnecting' : timer ? 'Replay' : selected ? 'Inspecting' : 'Live';
  root.innerHTML = `<div class="flow-header">
    <h2>Company map <span class="live"><i class="dot ${feed.connected ? '' : 'offline'}"></i>${mode}</span></h2>
    <div class="actions">
      <button class="btn" data-flow="tools" aria-pressed="${includeTools}">${includeTools ? icon('check', 14) : icon('plus', 14)}Tools &amp; checks</button>
      ${selected ? '<button class="btn primary" data-flow="live">Back to live</button>' :
        `<button class="btn" data-flow="replay" title="Replay the latest request without sending anything" ${current ? '' : 'disabled'}>${icon('play', 14)}Replay</button>`}
      <button class="icon-btn" data-flow="top" aria-label="Back to the top" title="Back to the top">${icon('back', 16)}</button>
    </div></div>
    <p class="flow-caption">Actors enforce rules. Agents propose actions. Dotted lines are possible routes; solid lines show traffic for the selected request.</p>
    <div class="flow-grid">
      <div class="map-scroll" tabindex="0" aria-label="Organization diagram">${diagram(trace, current)}</div>
      <section class="message-feed"><h3>${includeTools ? 'Recent activity' : 'Recent messages'} <small>Newest first</small></h3>
        <div class="message-list">${packets.length ? packets.slice().reverse().map(p =>
          `<button data-packet="${p.id}" aria-pressed="${p.id === current.id}" title="${esc(p.label)}">
            <b>${esc(label(p))}</b><time>${time(p.ts)}</time>
            <span>${esc(readable(p.from))} &rarr; ${esc(readable(p.to))}</span></button>`).join('')
          : '<p>Start a request to watch the company pass messages. No traffic observed yet for this run.</p>'}
        </div></section>
    </div>
    ${current ? `<div class="current-message"><code>${esc(current.ticket)}</code>
      <span>${esc(current.from)}</span>${icon('arrow', 14)}<strong>${esc(label(current))}</strong>${icon('arrow', 14)}<span>${esc(current.to)}</span></div>` : ''}
    ${feed.gap ? '<small>The stream was interrupted. Some messages may be missing.</small>' : ''}`;
  const list = root.querySelector('.message-list');
  const map = root.querySelector('.map-scroll');
  if (map.scrollWidth > map.clientWidth && current) {
    const ends = [...map.querySelectorAll('.hot')].map(e => e.getBoundingClientRect());
    if (ends.length === 2) {
      map.scrollLeft = (ends[0].left + ends[1].right - map.clientWidth) / 2 - map.getBoundingClientRect().left;
    }
  }
  if (selected) {
    list.scrollTop = scrollTop;
    const item = list.querySelector('[aria-pressed="true"]');
    if (item && (item.offsetTop < list.scrollTop || item.offsetTop + item.offsetHeight > list.scrollTop + list.clientHeight)) {
      list.scrollTop = item.offsetTop;
    }
  }
}

root.addEventListener('click', event => {
  const button = event.target.closest('button');
  if (!button) return;
  if (button.dataset.flow === 'top') return window.scrollTo(0, 0);
  stop();
  if (button.dataset.flow === 'tools') includeTools = !includeTools;
  if (button.dataset.packet) selected = visible().find(p => p.id === Number(button.dataset.packet));
  if (button.dataset.flow === 'replay') {
    const packets = visible();
    const trace = packets.filter(p => p.ticket === packets.at(-1)?.ticket);
    selected = trace.shift();
    timer = setInterval(() => {
      if (!trace.length) stop();
      else selected = trace.shift();
      draw();
    }, 850);
  }
  draw();
});

export function update(state, frame) {
  root.hidden = !state.topology || state.run !== frame.run;
  if (root.hidden || feed === frame) return;
  const switched = run !== state.run;
  if (switched) {
    stop();
    run = state.run;
    root.dataset.run = run;
    topology = state.topology;
  }
  const prior = !switched && visible().at(-1);
  const connectionChanged = feed?.connected !== frame.connected || feed?.gap !== frame.gap;
  feed = frame;
  if (switched || connectionChanged || (!timer && !selected && prior?.id !== visible().at(-1)?.id)) draw();
}
