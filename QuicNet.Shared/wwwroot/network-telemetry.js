(() => {
  const windowMs = 10 * 60 * 1000, maxPoints = 600;
  const number = value => Number.isFinite(Number(value)) && value !== null && value !== '' ? Math.max(0, Number(value)) : null;
  function identity(item) {
    const t = item.telemetry || {};
    if (t.correlationId != null) return JSON.stringify([item.peerId, item.transportType, t.correlationId]);
    return JSON.stringify([item.peerId, item.transportType,
      t.nativeLocalEndpoint || '', t.nativeRemoteEndpoint || item.protocolId || item.protocolName || '', t.handshakeDurationMs ?? '']);
  }
  function unique(items) {
    const connections = new Map();
    for (const item of items) {
      const key = identity(item), previous = connections.get(key);
      if (!previous || number(item.telemetry?.sendTotalBytes) >= number(previous.telemetry?.sendTotalBytes)) connections.set(key, item);
    }
    return [...connections.values()];
  }
  const counters = {
    tx: 'sendTotalBytes', rx: 'recvTotalBytes', sent: 'sendTotalPackets', suspected: 'sendSuspectedLostPackets',
    spurious: 'sendSpuriousLostPackets', congestion: 'sendCongestionCount', persistent: 'sendPersistentCongestionCount',
    ecn: 'sendEcnCongestionCount', reordered: 'recvReorderedPackets', recvDropped: 'recvDroppedPackets'
  };
  function difference(current, previous, key) {
    if (!previous || current[key] === null || previous[key] === null || current[key] < previous[key]) return null;
    return current[key] - previous[key];
  }
  function combine(values, key, merge = (a, b) => a + b) {
    const available = values.map(value => value[key]).filter(value => value !== null);
    return available.length ? available.reduce((a, b) => merge(a, b)) : null;
  }
  function average(values, key) {
    const available = values.map(value => value[key]).filter(value => value !== null);
    return available.length ? available.reduce((a, b) => a + b, 0) / available.length : null;
  }
  const lossRate = (lost, sent) => lost !== null && sent > 0 ? Math.min(100, lost * 100 / sent) : null;
  class History {
    constructor() { this.points = []; this.previous = new Map(); }
    tail(at, peak, key, since = -Infinity) {
      if (peak === null) return null;
      const recent = [peak];
      for (let i = this.points.length - 1; i >= 0 && this.points[i].at >= Math.max(at - 120000, since); i--) {
        const point = this.points[i];
        const value = (key === undefined ? point : point.links.get(key))?.rttPeak;
        if (value != null) recent.push(value);
      }
      recent.sort((a, b) => a - b);
      return recent[Math.ceil(.99 * recent.length) - 1];
    }
    sample(items, at = Date.now()) {
      const last = this.points.at(-1);
      if (last && at < last.at) { this.points = []; this.previous.clear(); }
      else if (last && at - last.at < 1000) return null;
      const next = new Map(), links = new Map();
      for (const item of unique(items)) {
        const t = item.telemetry || {}, key = identity(item);
        const current = { at, maxRtt: number(t.maxRttMs) };
        for (const [name, field] of Object.entries(counters)) current[name] = number(t[field]);
        const before = this.previous.get(key);
        const seconds = before ? (at - before.at) / 1000 : 0;
        // A new or reset connection establishes a baseline for cumulative counters.
        const previous = seconds > 0 && seconds <= 15 &&
          !['sent', 'tx', 'rx'].some(field => current[field] !== null && before[field] !== null && current[field] < before[field]) ? before : null;
        current.rttSince = previous?.rttSince ?? at;
        const delta = field => difference(current, previous, field);
        const sent = delta('sent'), suspected = delta('suspected'), spurious = delta('spurious');
        const lost = suspected === null ? null : Math.max(0, suspected - (spurious ?? 0));
        const tx = delta('tx'), rx = delta('rx');
        const rtt = number(t.rttMs);
        // A newly recorded transport maximum can reveal a spike between status updates.
        const rttPeak = previous?.maxRtt != null && current.maxRtt > previous.maxRtt ? Math.max(rtt ?? 0, current.maxRtt) : rtt;
        links.set(key, { at, name: item.peerName || item.peerId || 'Contacto', endpoint: t.nativeRemoteEndpoint || '',
          transport: /^wan$/i.test(item.transportType) ? 'WAN' : item.transportType || 'QUIC',
          connections: 1, rtt, rttPeak, rttTail: this.tail(at, rttPeak, key, current.rttSince),
          variation: number(t.rttVarianceMs), cwnd: number(t.sendCongestionWindow), algorithm: t.congestionAlgorithm,
          sent: lost === null ? null : sent, lost, loss: lossRate(lost, sent), reordered: delta('reordered'), recvDropped: delta('recvDropped'),
          tx: tx === null ? null : tx / seconds, rx: rx === null ? null : rx / seconds,
          congestion: delta('congestion'), persistent: delta('persistent'), ecn: delta('ecn') });
        next.set(key, current);
      }
      const samples = [...links.values()];
      const point = {at, links, connections: links.size, rtt: average(samples, 'rtt'), variation: average(samples, 'variation'),
        rttPeak: combine(samples, 'rttPeak', Math.max), transport: [...new Set(samples.map(link => link.transport))].join(' / '),
        algorithm: [...new Set(samples.map(link => link.algorithm).filter(Boolean))].join(' / ')};
      for (const field of ['cwnd', 'tx', 'rx', 'congestion', 'persistent', 'ecn', 'reordered', 'recvDropped']) point[field] = combine(samples, field);
      const lossSamples = samples.filter(link => link.sent !== null);
      point.lost = combine(lossSamples, 'lost');
      point.loss = lossRate(point.lost, combine(lossSamples, 'sent'));
      point.rttTail = this.tail(at, point.rttPeak);
      if (!links.size) point.tx = point.rx = 0;
      this.previous = next;
      this.points.push(point);
      while (this.points.length > maxPoints || this.points[0]?.at < at - windowMs) this.points.shift();
      return point;
    }
  }
  const decimal = digits => new Intl.NumberFormat('es-ES', {minimumFractionDigits:digits, maximumFractionDigits:digits}).format;
  const tenths = decimal(1), hundredths = decimal(2);
  const definitions = {
    connections:{title:'Conexiones activas',keys:['connections'],format:v => String(Math.round(v))},
    rtt:{title:'Latencia QUIC',keys:['rtt','rttPeak','rttTail'],labels:['RTT','Pico','P99'],format:v => tenths(v) + ' ms'},
    loss:{title:'Pérdida estimada en el envío',keys:['loss'],format:v => hundredths(v) + ' %'},
    cwnd:{title:'Ventana de congestión',keys:['cwnd'],format:v => bytes(v)},
    traffic:{title:'Tráfico de red',keys:['tx','rx'],labels:['↑ Enviado','↓ Recibido'],format:v => bytes(v) + '/s'},
    congestion:{title:'Eventos de congestión QUIC',keys:['congestion'],format:v => String(Math.round(v))}
  };
  function bytes(value) {
    const units = ['B','KB','MB','GB']; let unit = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return (unit ? tenths(value) : Math.round(value)) + ' ' + units[unit];
  }
  const history = new History();
  let range = 5 * 60 * 1000, scheduled = false, host, charts = [], points = [];
  let connectionSelect, liveButton, inspectedAt = null, inspectedChart = null;
  const visible = () => host && !document.hidden && document.body.dataset.page === 'settings' &&
    document.getElementById('networkDiagnostics').open && !host.classList.contains('hidden') && host.getClientRects().length;
  const svgNode = (name, attrs = {}, text) => {
    const element = document.createElementNS('http://www.w3.org/2000/svg', name);
    for (const [key,value] of Object.entries(attrs)) element.setAttribute(key, value);
    if (text !== undefined) element.textContent = text;
    return element;
  };
  const display = (value, format) => value == null ? '—' : format(value);
  const count = value => value.toLocaleString('es');
  const timeLabel = at => new Date(at).toLocaleTimeString([], {hour:'2-digit',minute:'2-digit',second:'2-digit'});
  const rate = value => bytes(value) + '/s';
  function refreshConnections() {
    const links = new Map();
    for (const point of history.points) for (const [key, value] of point.links) links.set(key, value);
    const selected = connectionSelect.value;
    const options = [['', 'Todas las conexiones'], ...[...links].map(([key, link]) =>
      [key, [link.name, link.transport, link.endpoint].filter(Boolean).join(' · ')])];
    if (options.length === connectionSelect.options.length && options.every(([key, name], index) =>
      connectionSelect.options[index].value === key && connectionSelect.options[index].text === name)) return;
    connectionSelect.replaceChildren(...options.map(([key, name]) => new Option(name, key)));
    connectionSelect.value = links.has(selected) ? selected : '';
  }
  function showReading() {
    const selected = inspectedAt === null ? null : points.find(point => point.at === inspectedAt);
    if (!selected) inspectedAt = null;
    const point = selected || points.at(-1);
    liveButton.disabled = !selected;
    QP.setText('telemetryReadingTime', selected ? 'Muestra de las ' + timeLabel(selected.at) : 'Última muestra');
    QP.setText('kpiQuicConnections', point?.connections ?? 0);
    QP.setText('kpiQuicTransports', point?.transport || 'Sin conexión activa');
    QP.setText('kpiQuicTxRate', '↑ ' + display(point?.tx, rate));
    QP.setText('kpiQuicRxRate', '↓ ' + display(point?.rx, rate));
    QP.setText('kpiQuicPackets', display(point?.reordered, n => `${count(n)} paquetes recibidos fuera de orden`));
    QP.setText('kpiQuicRtt', display(point?.rtt, definitions.rtt.format));
    QP.setText('kpiQuicRttRange', 'Variación RTT · ' + display(point?.variation, definitions.rtt.format));
    QP.setText('kpiQuicRttPeak', 'Pico ' + display(point?.rttPeak, definitions.rtt.format));
    QP.setText('kpiQuicRttTail', 'P99 ' + display(point?.rttTail, definitions.rtt.format));
    QP.setText('kpiQuicLoss', display(point?.loss, definitions.loss.format));
    QP.setText('kpiQuicLossDetails', `Tx ${display(point?.lost, count)} pérdidas · Rx ${display(point?.recvDropped, count)} descartes`);
    QP.setText('kpiQuicCwnd', display(point?.cwnd, bytes));
    QP.setText('kpiQuicAlgorithm', point?.algorithm || 'Algoritmo sin datos');
    QP.setText('kpiQuicCongestion', display(point?.congestion, count));
    QP.setText('kpiQuicCongestionDetails', `${display(point?.persistent, count)} ${point?.persistent === 1 ? 'persistente' : 'persistentes'} · ${display(point?.ecn, count)} ECN`);
    for (const chart of charts) {
      chart.tip.hidden = chart !== inspectedChart || !selected;
      if (!selected) { chart.cursor?.setAttribute('visibility', 'hidden'); continue; }
      const x = chart.x(selected.at);
      chart.cursor.setAttribute('x1', x);
      chart.cursor.setAttribute('x2', x);
      chart.cursor.removeAttribute('visibility');
      if (!chart.tip.hidden) {
        const {definition} = chart;
        const values = definition.keys.map((key, i) => (definition.labels ? definition.labels[i] + ' ' : '') +
          display(selected[key], definition.format));
        chart.tip.textContent = [timeLabel(selected.at), ...values].join(' · ');
      }
    }
  }
  function inspect(chart, index) {
    if (!points[index] || inspectedAt === points[index].at && inspectedChart === chart) return;
    inspectedAt = points[index].at;
    inspectedChart = chart;
    showReading();
  }
  function clearReading() { inspectedAt = null; inspectedChart = null; showReading(); }
  function draw() {
    scheduled = false;
    if (!visible()) return;
    const end = history.points.at(-1)?.at ?? Date.now(), start = end - range;
    refreshConnections();
    const key = connectionSelect.value;
    const gaps = Object.fromEntries(Object.values(definitions).flatMap(definition => definition.keys.map(field => [field, null])));
    points = history.points.filter(point => point.at >= start).map(point => key ? point.links.get(key) ??
      { ...gaps, at: point.at, connections: 0 } : point);
    for (const chart of charts) {
      const {svg,definition} = chart;
      const width = Math.max(180,svg.clientWidth), height = 132, right = width-8, top=12, bottom=104;
      const values = points.flatMap(point => definition.keys.map(key => point[key])).filter(v => v !== null);
      const peak = Math.max(0,...values);
      const step = ['connections', 'congestion'].includes(definition.keys[0]);
      const max = step ? Math.max(2,Math.ceil(peak / 2) * 2) : Math.max(1,peak*1.1);
      const left = Math.max(58, definition.format(max).length * 6 + 8);
      const y = value => bottom - value / max * (bottom-top);
      chart.x = time => left + (time-start)/range*(right-left);
      chart.time = (clientX, box) => start + Math.max(0, Math.min(1, ((clientX - box.left) * width / box.width - left) / (right - left))) * range;
      svg.setAttribute('viewBox',`0 0 ${width} ${height}`); svg.replaceChildren();
      svg.setAttribute('aria-label',definition.title + '. Historial de los últimos ' + range/60000 + ' minutos. Usa las flechas para consultar muestras.');
      for (const fraction of [0,.5,1]) {
        const lineY = top+(bottom-top)*fraction;
        svg.append(svgNode('line',{x1:left,x2:right,y1:lineY,y2:lineY,class:'net-chart-grid'}));
        svg.append(svgNode('text',{x:left-6,y:lineY+4,'text-anchor':'end',class:'net-chart-axis'},definition.format(max*(1-fraction))));
      }
      svg.append(svgNode('text',{x:left,y:125,class:'net-chart-axis'},'−'+range/60000+' min'),svgNode('text',{x:right,y:125,'text-anchor':'end',class:'net-chart-axis'},'Ahora'));
      definition.keys.forEach((key,series) => {
        let path = '', previous = null;
        for (const [index, point] of points.entries()) {
          if (point[key] === null) { previous=null; continue; }
          const x = chart.x(point.at), valueY = y(point[key]);
          const continues = previous && point.at - previous.at <= 15000;
          const next = points[index + 1];
          if (!continues && (!next || next[key] === null || next.at - point.at > 15000)) {
            svg.append(svgNode('circle',{cx:x,cy:valueY,r:2.5,class:'net-chart-point net-chart-series-'+series}));
          }
          if (continues && step) path += ` H${x.toFixed(1)} V${valueY.toFixed(1)}`;
          else path += ` ${continues ? 'L':'M'}${x.toFixed(1)},${valueY.toFixed(1)}`;
          previous = point;
        }
        svg.append(svgNode('path',{d:path.trim(),class:'net-chart-line net-chart-series-'+series}));
      });
      if (!values.length) svg.append(svgNode('text',{x:width/2,y:58,'text-anchor':'middle',class:'net-chart-empty'},'Sin muestras en este intervalo'));
      chart.cursor = svgNode('line',{y1:top,y2:bottom,class:'net-chart-cursor',visibility:'hidden'}); svg.append(chart.cursor);
    }
    showReading();
  }
  function requestDraw() {
    if (scheduled || !visible()) return;
    scheduled=true; requestAnimationFrame(draw);
  }
  window.NetworkTelemetry = {History, identity, unique, update(items, at) {history.sample(items,at); requestDraw();}};
  document.addEventListener('DOMContentLoaded', () => {
    host=document.getElementById('quicTelemetrySection'); if (!host) return;
    connectionSelect = document.getElementById('telemetryConnection');
    liveButton = document.getElementById('telemetryLive');
    charts=[...host.querySelectorAll('[data-net-chart]')].map(svg => {
      const chart={svg,definition:definitions[svg.dataset.netChart],tip:svg.parentElement.querySelector('.net-chart-tip')};
      chart.tip.setAttribute('role','status');
      const inspectPointer = event => {
        if (!points.length) return;
        const time = chart.time(event.clientX, svg.getBoundingClientRect());
        const nearest=points.reduce((best,point,index)=>Math.abs(point.at-time)<Math.abs(points[best].at-time)?index:best,0);
        inspect(chart,nearest);
      };
      svg.addEventListener('click', inspectPointer);
      svg.addEventListener('focus', () => {
        if (inspectedAt !== null) inspect(chart, points.findIndex(point => point.at === inspectedAt));
      });
      svg.addEventListener('keydown',event => {
        if (!['ArrowLeft','ArrowRight','Home','End','Escape'].includes(event.key)) return;
        event.preventDefault();
        if(event.key==='Escape') {clearReading();return;}
        const current = inspectedAt === null ? points.length - 1 : points.findIndex(point => point.at === inspectedAt);
        const index=event.key==='Home'?0:event.key==='End'?points.length-1:current+(event.key==='ArrowLeft'?-1:1);
        inspect(chart,Math.max(0,Math.min(points.length-1,index)));
      });
      return chart;
    });
    document.getElementById('telemetryRange').addEventListener('change',event=>{range=Number(event.target.value)*60000;requestDraw();});
    connectionSelect.addEventListener('change', requestDraw);
    liveButton.addEventListener('click', clearReading);
    document.getElementById('networkDiagnostics').addEventListener('toggle',requestDraw);
    QP.on('settings_section_changed',requestDraw);
    QP.on('view_changed',requestDraw);
    new ResizeObserver(requestDraw).observe(host);
    document.addEventListener('visibilitychange',requestDraw);
    requestDraw();
  });
})();
