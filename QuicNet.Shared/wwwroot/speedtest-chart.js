// Draws the speed of a test over time. Phases share one scale, so they can be compared at a glance.
// Phases without samples, such as a result read back from the history, show their average.
(() => {
  const SVG = 'http://www.w3.org/2000/svg';
  const names = {Download: 'Bajada', Upload: 'Subida', Both: 'Simultánea'};
  const directions = ['Download', 'Upload'];
  const samples = new Map();
  let host, plot, scale, tip, cursor, columns = [], top = 1;

  const round = value => value >= 100 ? Math.round(value).toLocaleString('es') : value.toLocaleString('es', {maximumFractionDigits: 1});

  function ceiling(value) {
    const step = 10 ** Math.floor(Math.log10(Math.max(value, 1)));
    return [1, 1.5, 2, 3, 4, 5, 7.5, 10].map(n => n * step).find(n => n >= value);
  }

  function node(name, attributes) {
    const item = document.createElementNS(SVG, name);
    for (const [key, value] of Object.entries(attributes)) item.setAttribute(key, value);
    return item;
  }

  function init() {
    host = document.getElementById('speedTestChart');
    if (!host || !document.createElementNS) return false;
    if (plot) return true;
    plot = node('svg', {viewBox: '0 0 1000 100', preserveAspectRatio: 'none', 'aria-hidden': 'true'});
    scale = QP.el('div', 'speed-chart-scale');
    cursor = QP.el('div', 'speed-chart-cursor');
    tip = QP.el('div', 'speed-chart-tip');
    cursor.hidden = tip.hidden = true;
    host.append(plot, scale, cursor, tip);
    host.addEventListener('pointermove', inspect);
    host.addEventListener('pointerleave', () => { cursor.hidden = tip.hidden = true; });
    return true;
  }

  // at is the elapsed share of the phase, from 0 to 1.
  function add(phase, direction, at, mbps) {
    if (!Number.isFinite(at) || !Number.isFinite(mbps) || mbps < 0) return;
    const key = phase + direction;
    if (!samples.has(key)) samples.set(key, []);
    const line = samples.get(key);
    const last = line.at(-1);
    if (last && at <= last.at) last.mbps = mbps;
    else line.push({at: Math.min(at, 1), mbps});
  }

  function line(column, direction) {
    const measured = samples.get(column.mode + direction);
    if (measured?.length > 1) return measured;
    const average = column.stage?.[direction === 'Download' ? 'downloadMbps' : 'uploadMbps'];
    return column.stage && Number.isFinite(average) ? [{at: 0, mbps: average, average: true}, {at: 1, mbps: average, average: true}] : [];
  }

  function render(modes, stages, visible) {
    if (!init()) return;
    host.hidden = !visible;
    if (!visible) return;
    columns = modes.map((mode, index) => {
      const column = {mode, stage: stages.find(stage => stage.mode === mode), start: index * 1000 / modes.length, width: 1000 / modes.length};
      column.lines = directions.filter(direction => mode === 'Both' || mode === direction)
        .map(direction => ({direction, points: line(column, direction)})).filter(item => item.points.length);
      return column;
    });
    top = ceiling(Math.max(1, ...columns.flatMap(column => column.lines.flatMap(item => item.points.map(point => point.mbps)))));
    const items = [];
    for (const y of [0.5, 50]) items.push(node('line', {class: 'grid', x1: 0, x2: 1000, y1: y, y2: y}));
    for (const column of columns.slice(1)) items.push(node('line', {class: 'phase', x1: column.start, x2: column.start, y1: 0, y2: 100}));
    for (const column of columns) for (const {direction, points} of column.lines) {
      const place = point => `${(column.start + point.at * column.width).toFixed(1)},${(100 - 96 * point.mbps / top).toFixed(2)}`;
      const path = points.map(place).join(' L');
      const x = point => (column.start + point.at * column.width).toFixed(1);
      items.push(node('path', {class: 'area ' + direction, d: `M${x(points[0])},100 L${path} L${x(points.at(-1))},100 Z`}),
        node('path', {class: 'line ' + direction, d: 'M' + path}));
    }
    plot.replaceChildren(...items);
    scale.replaceChildren(QP.el('span', '', round(top) + ' Mbps'), QP.el('span', '', round(top / 2)));
  }

  function inspect(event) {
    const box = host.getBoundingClientRect();
    const x = Math.max(0, Math.min(999.9, (event.clientX - box.left) / box.width * 1000));
    const column = columns[Math.floor(x / 1000 * columns.length)];
    if (!column?.lines.length) { cursor.hidden = tip.hidden = true; return; }
    const at = (x - column.start) / column.width;
    const rows = column.lines.map(({direction, points}) => {
      const point = points.reduce((best, item) => Math.abs(item.at - at) < Math.abs(best.at - at) ? item : best);
      const row = QP.el('span', '', names[direction] + (point.average ? ' (media)' : '') + ' · ' + round(point.mbps) + ' Mbps');
      row.dataset.direction = direction;
      return row;
    });
    tip.replaceChildren(QP.el('strong', '', names[column.mode]), ...rows);
    cursor.hidden = tip.hidden = false;
    cursor.style.left = x / 10 + '%';
    tip.style.left = x / 10 + '%';
    tip.toggleAttribute('data-flip', x > 600);
  }

  window.SpeedChart = {add, render, reset: () => samples.clear()};
})();
