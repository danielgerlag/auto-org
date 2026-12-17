import { button, el } from './ui.js';

const amber = '#ffbe62', green = '#60e1b1', violet = '#b7a2ff', accent = '#69d9ff';
const colors = { actor: accent, agent: violet, judge: violet, decision: violet, role: amber };

function renderer(canvas, scene, count) {
  const { nodes, positions, visits, width, boxWidth, boxHeight, edges, lines } = scene;
  const height = positions.get(nodes.at(-1).id).y + boxHeight + 42;
  const scale = Math.min(1200 / width, 540 / height, 2);
  const arrow = new Path2D('M0 0L-11 -5L-11 5Z');
  const routes = lines.map(line => {
    const length = line.getTotalLength();
    const tip = line.getPointAtLength(length), tail = line.getPointAtLength(Math.max(0, length - 2));
    return { path: new Path2D(line.getAttribute('d')), length, tip, angle: Math.atan2(tip.y - tail.y, tip.x - tail.x) };
  });
  const hasInferred = edges.some(edge => edge.first < edge.confirmed);
  const ctx = canvas.getContext('2d');
  function text(value, x, y, size, color, maxWidth) {
    ctx.font = `600 ${size}px system-ui, sans-serif`;
    ctx.fillStyle = color;
    ctx.fillText(value, x, y, maxWidth);
  }
  return (step, index, progress) => {
    ctx.fillStyle = '#0a101d';
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    text('AUTOORG   /   FLIGHT REPLAY', 40, 50, 19, accent, 940);
    if (hasInferred) text('Dashed = inferred from topology', 490, 50, 17, violet, 480);
    text(`${index + 1} / ${count}`, 1050, 50, 20, '#dae7ff', 190);
    text(step.kind ?? 'Event', 40, 673, 22, amber, 560);
    text(step.id ?? 'Unmatched event', 640, 673, 22, '#f1f6ff', 600);
    ctx.fillStyle = accent;
    ctx.fillRect(0, 712, canvas.width * (index + progress) / count, 8);
    ctx.save();
    ctx.translate((1280 - width * scale) / 2, (704 - height * scale) / 2);
    ctx.scale(scale, scale);
    for (const [i, edge] of edges.entries()) {
      if (edge.first > index) break;
      const current = edge.key === step.key;
      const inferred = index < edge.confirmed;
      ctx.strokeStyle = current ? amber : inferred ? violet : green;
      ctx.lineWidth = current ? 3 : 2;
      ctx.setLineDash(inferred ? [5, 5] : []);
      const { path, length, tip, angle } = routes[i];
      ctx.stroke(path);
      ctx.save();
      ctx.translate(tip.x, tip.y);
      ctx.rotate(angle);
      ctx.fillStyle = ctx.strokeStyle;
      ctx.fill(arrow);
      ctx.restore();
      if (current && progress < .72) {
        const point = lines[i].getPointAtLength(length * progress / .72);
        ctx.beginPath();
        ctx.arc(point.x, point.y, 5, 0, 2 * Math.PI);
        ctx.fillStyle = amber;
        ctx.fill();
      }
    }
    ctx.setLineDash([]);
    for (const { id, kind, label, subtitle } of nodes) {
      if (visits.get(id) > index) break;
      const { x, y } = positions.get(id);
      const current = id === step.id;
      const tone = current ? amber : colors[kind] ?? '#9aaecb';
      const { failures, events } = step.counters.get(id);
      ctx.beginPath();
      ctx.roundRect(x, y, boxWidth, boxHeight, 13);
      ctx.fillStyle = current ? '#35291f' : '#162339';
      ctx.fill();
      ctx.lineWidth = current ? 3 : 1.5;
      ctx.strokeStyle = tone;
      ctx.stroke();
      text(kind.toUpperCase(), x + 14, y + 23, 11, tone, 92);
      text(label || id, x + 14, y + 45, 15, '#f1f6ff', 150);
      text(subtitle || '', x + 14, y + 64, 11, tone, 150);
      ctx.textAlign = 'right';
      text(failures ? `! ${failures}` : events || '', x + 164, y + 23, 12, failures ? '#ff8296' : green, 52);
      ctx.textAlign = 'left';
    }
    ctx.restore();
  };
}

async function recordVideo(scene, count, rate, advance, mimeType, signal, report) {
  const canvas = el('canvas');
  canvas.width = 1280;
  canvas.height = 720;
  const draw = renderer(canvas, scene, count);
  const stream = canvas.captureStream(30);
  let frame;
  try {
    const recorder = new MediaRecorder(stream, { mimeType, videoBitsPerSecond: 5000000 });
    const chunks = [];
    await new Promise((resolve, reject) => {
      recorder.ondataavailable = event => { if (event.data.size) chunks.push(event.data); };
      recorder.onerror = event => reject(event.error ?? new Error('Video encoder failed.'));
      recorder.onstop = () => {
        if (index === count) resolve();
        else reject(new Error('Recording stopped before the flight finished.'));
      };
      signal.onabort = () => reject(signal.reason);
      let index = -1, start, step;
      function tick(now) {
        try {
          if (index < 0 || now - start >= 1000 / rate) {
            if (++index === count) {
              recorder.stop();
              return;
            }
            start = now;
            step = advance(index);
            report(index + 1);
          }
          draw(step, index, (now - start) * rate / 1000);
          frame = requestAnimationFrame(tick);
        } catch (error) { reject(error); }
      }
      recorder.start();
      tick(performance.now());
    });
    if (!chunks.length) throw new Error('The browser produced no video.');
    return new Blob(chunks, { type: mimeType });
  } finally {
    cancelAnimationFrame(frame);
    stream.getTracks().forEach(track => track.stop());
  }
}

export function videoExport(signal, scene, count, speed, createStepper) {
  const mimeType = globalThis.HTMLCanvasElement?.prototype.captureStream &&
    ['video/webm;codecs=vp8', 'video/mp4', 'video/webm'].find(type => globalThis.MediaRecorder?.isTypeSupported(type));
  if (!mimeType) return el('small', 'muted', 'Video export unavailable in this browser');
  const status = el('small');
  status.setAttribute('role', 'status');
  let job;
  const action = button('Export video', async () => {
    if (job) {
      job.abort();
      return;
    }
    job = new AbortController();
    const cancel = () => job.abort();
    signal.addEventListener('abort', cancel, { once: true });
    action.textContent = 'Cancel export';
    try {
      const blob = await recordVideo(scene, count, speed(), createStepper(), mimeType, job.signal,
        step => { status.textContent = `Exporting ${step}/${count} · Keep tab visible`; });
      if (job.signal.aborted) return;
      const link = el('a');
      link.href = URL.createObjectURL(blob);
      link.download = `flight-replay.${mimeType.startsWith('video/mp4') ? 'mp4' : 'webm'}`;
      link.click();
      setTimeout(() => URL.revokeObjectURL(link.href), 30000);
      status.textContent = 'Video ready';
    } catch (error) {
      status.textContent = job.signal.aborted ? 'Export cancelled' : `Video export failed: ${error.message}`;
    } finally {
      signal.removeEventListener('abort', cancel);
      action.textContent = 'Export video';
      job = null;
    }
  });
  return el('div', 'row', action, status);
}
