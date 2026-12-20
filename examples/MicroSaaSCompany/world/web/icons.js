const paths = {
  pulse: 'M2 13h4l3-9 5 16 3-11 2 4h3',
  overview: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  inbox: 'M3 14l3-9h12l3 9v5H3z M3 14h5l2 2h4l2-2h5',
  lab: 'M3 6h4m5 0h9M7 4v4h5V4zM3 17h10m5 0h3m-8-2v4h5v-4z',
  product: 'M3 4h18v16H3z M3 9h18 M6 6.5h.4m2.6 0h.4 M7 16l3-3 3 2 4-3',
  helpdesk: 'M4 13v-2a8 8 0 0 1 16 0v5a4 4 0 0 1-4 4h-3 M4 11H3v5h4v-5H4 M20 11h1v5h-4v-5z',
  forge: 'M7 7v10m10-10c0 6-10 3-10 9 M5 5a2 2 0 1 0 4 0 2 2 0 1 0-4 0 M15 5a2 2 0 1 0 4 0 2 2 0 1 0-4 0 M5 19a2 2 0 1 0 4 0 2 2 0 1 0-4 0',
  buildcloud: 'M6 18a5 5 0 0 1-1-9 7 7 0 0 1 13.5 1A4 4 0 0 1 18 18 M12 20V10m-4 4 4-4 4 4',
  signal: 'M3 18v-4m4.5 4V8m4.5 10V4m4.5 14V9m4.5 9v-6',
  adsphere: 'M2 10 22 3l-7 19-4-9z M11 13 22 3',
  payflow: 'M4 6h12a4 4 0 0 1 0 8h-5l3-3m-3 3 3 3 M20 18H8a4 4 0 0 1 0-8h2',
  ledgerly: 'M4 5a2 2 0 0 1 2-2h13v18H6a2 2 0 0 1-2-2z M4 18a2 2 0 0 1 2-2h13 M8 7h7 M8 11h4',
  calls: 'm8 6-6 6 6 6m8-12 6 6-6 6M14 4l-4 16',
  market: 'M3 4v16h18 M6 15l5-5 3 3 7-8m-5 0h5v5',
  arrow: 'M4 12h16m-6-6 6 6-6 6',
  back: 'M20 12H4m6 6-6-6 6-6',
  exit: 'M6 18 18 6 M7 6h11v11',
  down: 'm6 9 6 6 6-6',
  next: 'm9 6 6 6-6 6',
  close: 'm6 6 12 12M6 18 18 6',
  check: 'm5 12 5 5 10-11',
  shield: 'm12 2 8 3v6c0 5-4 9-8 11-4-2-8-6-8-11V5z M8 12l3 3 5-6',
  play: 'M6 4v16l14-8z',
  pause: 'M7 5v14M17 5v14',
  plus: 'M5 12h14M12 5v14',
  clock: 'M3 12a9 9 0 1 0 18 0 9 9 0 1 0-18 0 M12 7v5l4 2',
  calendar: 'M3 5h18v16H3zM3 10h18 M8 3v4m8-4v4',
  rocket: 'M5 14c3-8 10-11 16-11 0 6-3 13-11 16z M7 10l-5 1 3 3m5 5 3 3 1-5 M4 18l-2 4 4-2 M13 9a2 2 0 1 0 4 0 2 2 0 1 0-4 0',
  people: 'M3 20v-1a6 6 0 0 1 6-6h2a6 6 0 0 1 6 6v1 M6 7a4 4 0 1 0 8 0 4 4 0 1 0-8 0 M17 4a3 3 0 0 1 0 6m1 4c3 1 4 3 4 6',
  wallet: 'M4 6 17 3v3M3 6h16v14H3z M21 11h-7v5h7z',
  bolt: 'm14 2-11 12h8l-1 8 11-13h-8z',
  money: 'M18 6c-2-3-11-3-11 2 0 6 11 2 11 8 0 5-10 5-12 1 M12 2v20',
  layers: 'm12 3 10 5-10 5L2 8z M2 12l10 5 10-5 M2 16l10 5 10-5',
  download: 'M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4',
  menu: 'M3 6h18M3 12h18M3 18h18',
  warning: 'M12 3 2 21h20z M12 10v4m0 3v.1',
  refresh: 'M19 8a8 8 0 1 0 .5 7 M19 3v6h-6',
  box: 'm12 2 9 5v10l-9 5-9-5V7z M3 7l9 5 9-5m-9 5v10M8 4l9 5',
  present: 'M3 4h18v13H3z M12 17v4m-4 0h8 M10 8l5 2.5-5 2.5z',
  compass: 'M2 12a10 10 0 1 0 20 0 10 10 0 1 0-20 0 M16.5 7.5l-2.5 6.5-6.5 2.5 2.5-6.5z',
  walkthroughs: 'M3 5l6-2 6 2 6-2v16l-6 2-6-2-6 2zM9 3v16m6-14v16',
};

export const vendors = {
  helpdesk: ['Helpdesk', '#57c7ff', 'Customer support'],
  forge: ['Forge', '#b79aff', 'Source control'],
  buildcloud: ['BuildCloud', '#729fff', 'Continuous delivery'],
  signal: ['Signal', '#ff867d', 'Reliability'],
  adsphere: ['AdSphere', '#ffc469', 'Paid acquisition'],
  payflow: ['PayFlow', '#9891ff', 'Billing'],
  ledgerly: ['Ledgerly', '#54d6a3', 'Accounting'],
};

export function icon(name, size = 18) {
  return `<svg class="icon" aria-hidden="true" width="${size}" height="${size}" viewBox="0 0 24 24"
    fill="${name === 'play' ? 'currentColor' : 'none'}" stroke="currentColor" stroke-width="${name === 'pause' ? 3 : 1.8}"
    stroke-linecap="round" stroke-linejoin="round"><path d="${paths[name]}"/></svg>`;
}

export function mark(name, size = 17) {
  return `<span class="mark" style="--ink:${vendors[name]?.[1] || 'var(--green)'}">${icon(name, size)}</span>`;
}
