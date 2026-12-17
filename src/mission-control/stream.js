// One connection per tab. A snapshot, not a replay of buffered patches, bridges
// disconnects and slow consumers: the host streams are deliberately lossy.
export function subscribe(receive, connection) {
  let source, retry;
  function open() {
    source = new EventSource('/api/stream');
    source.onmessage = ({ data }) => {
      let frame;
      try {
        frame = JSON.parse(data);
      } catch (error) {
        if (!(error instanceof SyntaxError)) throw error;
      }
      if (frame?.eventType === 'connected') connection(true);
      else if (typeof frame?.eventType === 'string') receive(frame);
      else receive({ eventType: 'resync' });
    };
    source.onerror = () => {
      connection(false);
      // EventSource normally reconnects itself, except after a terminal response.
      if (source.readyState === EventSource.CLOSED) retry = setTimeout(open, 10000);
    };
  }
  open();
  return () => {
    clearTimeout(retry);
    source.onmessage = source.onerror = null;
    source.close();
  };
}

export function mapEventKey({ eventType, payload }) {
  if (eventType.startsWith('role_task_')) return 'roleTasks';
  const data = payload?.data;
  if (eventType === 'packet') return JSON.stringify([data?.from, data?.to, data?.label]);
  if (eventType === 'node_status') return `node:${data?.nodeId}`;
  if (eventType === 'actor_state') return JSON.stringify([data?.actorName, data?.key]);
}

export function eventBatch(signal, apply, failed, { delay = 60, key } = {}) {
  let frames = [], timer, busy = false;
  const slots = new Map();
  function schedule() {
    if (!busy && !timer && frames.length && !signal.aborted) timer = setTimeout(flush, delay);
  }
  async function flush() {
    timer = null;
    if (signal.aborted) return;
    busy = true;
    const batch = frames;
    frames = [];
    slots.clear();
    try {
      await apply(batch);
    } catch (error) {
      if (!signal.aborted) failed(error);
    } finally {
      busy = false;
      schedule();
    }
  }
  signal.addEventListener('abort', () => {
    clearTimeout(timer);
    frames = [];
    slots.clear();
  }, { once: true });
  return frame => {
    if (signal.aborted || frames[0]?.eventType === 'resync') return;
    const id = key?.(frame);
    if (id === false) return;
    if (slots.has(id)) {
      frames[slots.get(id)] = frame;
      return;
    }
    if (frame.eventType === 'resync' || frames.length >= 256) {
      frames = [{ eventType: 'resync' }];
      slots.clear();
    } else {
      if (id != null) slots.set(id, frames.length);
      frames.push(frame);
    }
    schedule();
  };
}
