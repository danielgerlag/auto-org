import { button, el } from './ui.js';

export function camera(graph, width, height, selectedNode, playback = false, autofit = false) {
  const canvas = el('div', 'mc-canvas', graph);
  const zoom = el('input');
  zoom.type = 'range';
  zoom.min = 10;
  zoom.max = 250;
  zoom.step = 1;
  const scale = el('output');
  const tracking = el('input');
  tracking.type = 'checkbox';
  function follow() {
    if (!tracking.checked) return;
    const node = selectedNode();
    if (!node || !canvas.clientHeight) return;
    const rect = node.getBoundingClientRect(), frame = canvas.getBoundingClientRect();
    const dx = Math.min(0, rect.left - frame.left) + Math.max(0, rect.right - frame.left - canvas.clientWidth);
    const dy = Math.min(0, rect.top - frame.top) + Math.max(0, rect.bottom - frame.top - canvas.clientHeight);
    if (dx || dy) canvas.scrollBy({ left: dx, top: dy,
      behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth' });
  }
  tracking.onchange = follow;
  function resize(percent, x = canvas.clientWidth / 2, y = canvas.clientHeight / 2) {
    const before = graph.getBoundingClientRect?.();
    const frame = canvas.getBoundingClientRect?.();
    zoom.value = Math.max(10, Math.min(250, Math.round(percent)));
    graph.style.width = `${width * zoom.value / 100}px`;
    scale.textContent = `${zoom.value}%`;
    if (!before?.width) return;
    const after = graph.getBoundingClientRect();
    const ratio = after.width / before.width;
    canvas.scrollLeft += (frame.left + x - before.left) * ratio + after.left - frame.left - x;
    canvas.scrollTop += (frame.top + y - before.top) * ratio + after.top - frame.top - y;
  }
  function fit() {
    if (!canvas.clientWidth) return;
    resize(Math.floor(100 * Math.min(1.25, canvas.clientWidth / width, canvas.clientHeight / height)));
  }
  let manual = false;
  zoom.oninput = () => {
    manual = true;
    resize(Number(zoom.value));
  };
  resize(100);
  if (autofit) new ResizeObserver(() => {
    if (manual || !canvas.clientWidth) return;
    const widest = Math.min(1.25, canvas.clientWidth / width);
    canvas.style.setProperty('--fit-height', `${Math.ceil(height * widest)}px`);
    // Tall maps scroll instead of shrinking until their labels are unreadable.
    resize(Math.floor(100 * Math.min(widest, Math.max(.8, canvas.clientHeight / height))));
    canvas.scrollTop = 0;
  }).observe(canvas);
  else globalThis.requestAnimationFrame?.(() => {
    if (canvas.isConnected && width > canvas.clientWidth && canvas.clientWidth >= 560) fit();
  });
  const focus = button('Center node', () => {
    const node = selectedNode();
    if (!node) return;
    manual = true;
    resize(Math.max(100, Number(zoom.value)));
    const rect = node.getBoundingClientRect(), frame = canvas.getBoundingClientRect();
    canvas.scrollLeft += rect.left + rect.width / 2 - frame.left - canvas.clientWidth / 2;
    canvas.scrollTop += rect.top + rect.height / 2 - frame.top - canvas.clientHeight / 2;
  });
  canvas.onwheel = event => {
    if (!event.ctrlKey && !event.metaKey) return;
    event.preventDefault();
    manual = true;
    const rect = canvas.getBoundingClientRect();
    resize(zoom.value * Math.exp(-event.deltaY * .004), event.clientX - rect.left, event.clientY - rect.top);
  };
  let drag;
  canvas.onpointerdown = event => {
    if (event.button !== 0 || event.pointerType === 'touch' || event.target.closest('.mc-node,.mc-edge,.mc-approvals')) return;
    canvas.setPointerCapture(event.pointerId);
    drag = { id: event.pointerId, x: event.clientX + canvas.scrollLeft, y: event.clientY + canvas.scrollTop };
  };
  canvas.onpointermove = event => {
    if (event.pointerId !== drag?.id) return;
    tracking.checked = false;
    canvas.scrollLeft = drag.x - event.clientX;
    canvas.scrollTop = drag.y - event.clientY;
  };
  canvas.onlostpointercapture = () => { drag = null; };
  const controls = el('div', 'row mc-camera', button('Fit', () => {
    manual = true;
    fit();
  }), focus, el('label', 'row', 'Zoom', zoom, scale));
  if (playback) controls.append(el('label', 'row', tracking, 'Follow active node'));
  controls.title = 'Drag the canvas to pan. Ctrl or Command + scroll to zoom.';
  return { canvas, controls, follow, setHeight(value) {
    height = value;
    graph.setAttribute('viewBox', `0 0 ${width} ${height}`);
  } };
}
