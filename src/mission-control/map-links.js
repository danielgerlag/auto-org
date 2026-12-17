function route(boxes, from, to) {
  const a = boxes[from], b = boxes[to];
  const start = `M${a.x},${a.y}`, end = `L${b.x},${b.y}`;
  if (a.top === b.top) {
    if (to === from + 1) return start + end;
    const y = a.top === boxes[0].top ? a.bottom + 8 : a.top - 8;
    return `${start}V${y}H${b.x}${end}`;
  }

  // Use the row gutter for neighbors, the column gutter for longer runs.
  const next = boxes.find(box => box.top > a.top);
  if (b.top === next.top) {
    if (a.x === b.x) return start + end;
    const y = (a.bottom + b.top) / 2 + Math.sign(b.x - a.x) * 4;
    return `${start}V${y}H${b.x}${end}`;
  }
  const x = a.left === boxes[0].left && boxes[1].left !== a.left
    ? a.right + 10 : a.left - 10;
  return `${start}H${x}V${b.y}${end}`;
}

export function mapLinks(board, cards, links, signal) {
  if (!links.length || signal.aborted || typeof ResizeObserver === 'undefined')
    return { refresh() {}, dispose() {} };

  const svg = tag => document.createElementNS('http://www.w3.org/2000/svg', tag);
  const overlay = svg('svg');
  overlay.setAttribute('aria-hidden', 'true');
  Object.assign(overlay.style, {
    position: 'absolute', inset: '0', pointerEvents: 'none', zIndex: '-1',
    width: '100%', height: '100%', overflow: 'visible',
  });
  const paths = links.map(() => {
    const path = svg('path');
    path.setAttribute('fill', 'none');
    path.setAttribute('stroke-linejoin', 'round');
    overlay.append(path);
    return path;
  });
  board.append(overlay);

  function refresh() {
    links.forEach(({ edges }, i) => {
      const observed = edges.some(edge => edge.observed);
      const path = paths[i];
      path.setAttribute('stroke-width', Math.min(6, 1 + Math.sqrt(edges.length)));
      path.setAttribute('stroke', observed ? 'var(--accent)' : 'var(--muted)');
      path.setAttribute('opacity', observed ? '1' : '.45');
      path.setAttribute('stroke-dasharray', observed ? '7 4' : 'none');
      path.classList.toggle('mc-map-traffic', observed);
    });
  }

  const observer = new ResizeObserver(() => {
    const boxes = cards.map(card => {
      const { offsetLeft: left, offsetTop: top, offsetWidth: width, offsetHeight: height } = card;
      return { left, top, right: left + width, bottom: top + height, x: left + width / 2, y: top + height / 2 };
    });
    links.forEach(({ from, to }, i) => {
      paths[i].setAttribute('d', route(boxes, Math.min(from, to), Math.max(from, to)));
    });
  });
  observer.observe(board);
  cards.forEach(card => observer.observe(card));
  refresh();
  function dispose() {
    signal.removeEventListener('abort', dispose);
    observer.disconnect();
    overlay.remove();
  }
  signal.addEventListener('abort', dispose);
  return { refresh, dispose };
}
