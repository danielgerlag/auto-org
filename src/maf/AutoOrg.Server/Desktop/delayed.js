/** The page for work that failed: what is still retried, and what was given up. */
export async function delayed({ el, show, action, api, approve, when, sentence, words, needsSetup, back }) {
  // The routes behind the approval answer for developers. These are the same reasons for the owner.
  const reasons = {
    delivering: 'It is being tried right now, and that can still work. Nothing was changed. Look again in a moment.',
    confirmation_required: 'It may already have happened, so nothing was sent. Check that first.',
    changed: 'This changed in the meantime. Nothing was done. Look at it again.',
    no_failed_call: 'This changed in the meantime. Nothing was done. Look at it again.',
    invalid_status: 'This changed in the meantime. Nothing was done. Look at it again.',
    stale: 'The organization, or something it connects to, changed in the meantime. Nothing was done. Look at it again.',
  };

  const choose = (item, choice, label, done, { className, before } = {}) => action(label, async () => {
    const confirmed = before?.();
    let message = done;
    try { await approve({ delivery: { orgId: item.orgId, batchId: item.batchId, version: item.version, do: choice, confirmed } }); }
    catch (error) {
      if (error.code === 'setup_required') return needsSetup();
      if (error.status !== 404 && error.status !== 409) throw error;
      message = reasons[error.code] ?? error.message;
    }
    await render(message);
  }, className);

  function mayRepeat(item) {
    const checked = el('input', { type: 'checkbox', required: true });
    return [
      el('ul', { class: 'points' }, el('li', { class: 'danger' }, el('strong', {}, 'This may already have happened.'),
        el('p', {}, `It first failed ${when(item.firstFailedAt)}. The first try can have worked although the answer was an error or got lost. By now the service may not recognize a repeat, so sending it again could do it twice. A payment would be paid twice.`),
        el('p', {}, 'Look in the service itself first, for example in your bank’s list of payments. ' + (item.isCall ? 'If it did happen, choose “It already went through” below.' : 'If it did happen, don’t send it again.')))),
      el('label', { class: 'check' }, checked, 'I checked, and it did not happen.'),
      el('div', { class: 'actions' }, choose(item, 'resend', 'Send it again', 'It is sent again within a few seconds.', { before: () => {
        if (!checked.reportValidity()) throw new Error('Check first whether it already happened, then tick the box.');
        return true;
      } })),
    ];
  }

  const step = ({ text, details }) => el('li', {}, [text, ...Object.entries(details).map(([name, detail]) => `${sentence(name)}: ${detail}`)].join(' · '));

  // What the owner can do about work that stopped, besides sending it again.
  const settle = item => [
    item.isCall ? [
      el('p', { class: 'answer' }, `Did you find that it went through? Then it counts as done and isn’t sent again. ${item.after.length ? 'What comes after it goes on.' : 'Nothing comes after it.'}`),
      el('div', { class: 'actions' }, choose(item, 'went-through', 'It already went through', item.after.length
        ? 'It counts as done. What comes after it goes on within a few seconds.' : 'It counts as done. Nothing was left to do after it.')),
    ] : [],
    el('details', {}, el('summary', {}, 'Give it up instead'),
      el('ul', { class: 'points' }, el('li', { class: 'danger' }, el('strong', {}, 'None of this will happen, and it can’t be brought back:'),
        el('ul', {}, el('li', {}, `${item.effect}, unless it already went through`), item.after.map(step)))),
      el('div', { class: 'actions' }, choose(item, 'drop', 'Drop it', 'It was dropped, with everything after it.'))),
  ].flat();

  const card = item => el('div', { class: 'card' },
    el('strong', {}, item.effect), el('p', { class: 'muted' }, `${words(item.orgName)}${item.draft ? ' (draft)' : ''}`),
    el('dl', {}, [
      ...Object.entries(item.details).map(([name, text]) => [sentence(name), text]),
      ...(item.reference ? [['Reference sent', item.reference]] : []),
      ['Failing since', item.firstFailedAt ? when(item.firstFailedAt) : '—'],
      ...(item.stopped ? [] : [
        ['Next try', item.nextAttemptAt && new Date(item.nextAttemptAt) > new Date() ? when(item.nextAttemptAt) : 'In a moment'],
        ['Gives up', item.givesUpAt ? `${when(item.givesUpAt)} at the latest` : '—'],
      ]),
    ].flatMap(([name, text]) => [el('dt', {}, name), el('dd', {}, text)])),
    item.lastError ? el('div', { class: 'points' }, el('p', { class: 'muted' }, 'Last error:'), el('pre', {}, item.lastError)) : null,
    item.stopped && item.after.length ? el('div', { class: 'points' }, el('p', { class: 'muted' }, 'Comes after it:'), el('ul', {}, item.after.map(step))) : null,
    !item.stopped ? el('div', { class: 'actions' },
      choose(item, 'retry', 'Retry now', 'It is tried again within a few seconds.', { className: 'primary' }),
      choose(item, 'stop', 'Stop', 'Stopped. It isn’t tried again unless you send it again.'))
      : [...(item.needsConfirmation ? mayRepeat(item)
        : [el('div', { class: 'actions' }, choose(item, 'resend', 'Send it again', 'It is sent again within a few seconds.', { className: 'primary' }))]), ...settle(item)]);

  let from = 0;
  const turn = (label, to) => action(label, () => { from = to; return render(); });

  async function render(message) {
    const { enrolled, items, total } = await api(`delayed?from=${from}`);
    // The last ones on this page got through.
    if (!items.length && from > 0) { from = 0; return render(message); }
    if (items.length && !enrolled) return needsSetup();
    const [retried, stopped] = [items.filter(item => !item.stopped), items.filter(item => item.stopped)];
    show(items.length ? 'Delayed and stopped work' : 'No work is delayed',
      message ? el('p', { class: 'notice', role: 'status' }, message) : null,
      el('p', { class: 'muted' }, items.length ? 'Only you can decide about these, with your passkey. Your AI app can’t.' : 'When something an organization does keeps failing, it appears here.'),
      total > items.length ? el('p', {}, `${from + 1} to ${from + items.length} of ${total}, the oldest first.`) : null,
      retried.length ? [el('h2', {}, 'Delayed'), el('p', { class: 'muted' }, 'It isn’t lost: it is tried again by itself. If you stop it, that ends. A try that was already made may still have worked.'), ...retried.map(card)] : null,
      stopped.length ? [el('h2', {}, 'Stopped'), el('p', { class: 'muted' }, 'It isn’t tried again by itself. Later calls for the same item can be waiting behind it.'), ...stopped.map(card)] : null,
      el('div', { class: 'actions' }, action('Look again', () => render()), from > 0 ? turn('Earlier ones', 0) : null,
        from + items.length < total ? turn('Later ones', from + items.length) : null), back());
  }

  await render();
}
