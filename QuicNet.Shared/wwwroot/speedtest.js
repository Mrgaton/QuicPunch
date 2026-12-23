(() => {
  let isRunning = false, phase = '', planMode = 'All', state = 'idle';
  let activePeerId = null, peerName = '', testId = null, baseline = null;
  let stages = [], liveUploadMbps = null, liveDownloadMbps = null;
  let liveUploadedBytes = 0, liveDownloadedBytes = 0, cancelIntent = false, revision = 0;
  let requestVersion = 0, clearingHistory = false;
  let phaseElapsedSeconds = 0, testedDuration = 0;
  const narrow = window.matchMedia?.('(max-width: 1100px)');
  let editing = false;
  function placeActions() {
    const measuring = state !== 'idle' && !editing;
    const layout = el('speedTestLayout');
    layout?.classList?.toggle('focused-result', measuring);
    const change = el('speedChange');
    if (change) change.hidden = !measuring || isRunning;
    const target = el(measuring ? 'speedTestResultActions' : 'speedTestSetupActions');
    const actions = el('speedTestActions');
    if (!target || !actions || actions.parentElement === target) return;
    const focused = document.activeElement;
    target.appendChild(actions);
    if (focused && actions.contains(focused)) focused.focus({preventScroll:true});
  }
  const history = [];
  const labels = { All: 'Prueba completa', Both: 'Subida y bajada simultáneas', Upload: 'Solo subida', Download: 'Solo bajada', 'Latencia en reposo': 'Latencia inicial' };
  const stateLabels = { idle: 'Sin iniciar', connecting: 'Conectando', running: 'En curso', completed: 'Completada', interrupted: 'Interrumpida', cancelled: 'Cancelada', error: 'No iniciada' };
  const el = id => document.getElementById(id);
  const setText = (id, text) => { const node = el(id); if (node) node.textContent = text; };
  const hide = (id, hidden) => el(id)?.classList.toggle('hidden', hidden);
  const ms = value => Number.isFinite(value) && value >= 0 ? value.toFixed(2) + ' ms' : 'No disponible';
  const speed = value => Number.isFinite(value) && value >= 0 ? value.toFixed(1) + ' Mbps' : 'Sin resultado';
  const bytes = value => QP.fmtBytes ? QP.fmtBytes(value || 0) : Math.round((value || 0) / 1048576) + ' MB';
  const matches = data => data && (!isRunning || !activePeerId || data.peerId === activePeerId);
  const modes = mode => mode === 'All' ? ['Download', 'Upload', 'Both'] : [mode];
  const selectedMode = () => ({ all: 'All', both: 'Both', upload: 'Upload', download: 'Download' })[el('speedTestMode')?.value] || 'All';
  const cancelled = error => /cancelad|cancelled|canceled/i.test(error || '');
  const make = (tag, text, className) => {
    const node = document.createElement(tag);
    if (text != null) node.textContent = text;
    if (className) node.className = className;
    return node;
  };

  function openLog(id) {
    window.DiagnosticEvents?.showRecent({category:'speedtest', search:id});
    QP.navigate('settings', '/settings.html?section=diagnostics&tab=tab-activity-logs');
  }

  function init() {
    narrow?.addEventListener('change', placeActions);
    el('speedChange')?.addEventListener('click', () => {
      editing = true;
      placeActions();
      (el('speedTestPeerSelectChoose') || el('speedTestPeerSelect')).focus();
    });
    el('speedTestLogLink')?.addEventListener('click', () => openLog(testId));
    el('startSpeedTestBtn')?.addEventListener('click', startTest);
    el('cancelSpeedTestBtn')?.addEventListener('click', cancelTest);
    for (const id of ['speedTestPeerSelect', 'speedTestDuration', 'speedTestMode']) el(id)?.addEventListener('change', () => {
      editing = true;
      placeActions();
      updateEstimate();
    });
    el('clearSpeedTestHistoryBtn')?.addEventListener('click', async () => {
      if (clearingHistory || !history.length) return;
      clearingHistory = true;
      renderHistory();
      try {
        const result = await QP.api('/api/speedtest/history/clear', { method: 'POST' });
        if (result?.success === false) throw new Error('History clear failed');
        history.length = 0;
      } catch { QP.toast('No se pudo limpiar el historial. Vuelve a intentarlo.', 'error'); }
      finally { clearingHistory = false; renderHistory(); }
    });
    if (window.QP && typeof QP.on === 'function') {
      QP.on('status_updated', updatePeerSelect);
      QP.on('view_changed', data => { if (data?.page === 'speedtest') return syncStatus(); });
      QP.on('speedtest_started', data => {
        if (!matches(data)) return;
        // The backend can deliver this after phase events, even after a very short run ends.
        if (!isRunning && state !== 'idle' && activePeerId === data.peerId) return;
        revision++;
        if (!isRunning) resetResults(data.peerId, data.peerName, data.mode);
        if (data.mode) planMode = data.mode;
        if (data.peerName) peerName = data.peerName;
        setState(phase ? 'running' : 'connecting');
        renderPhaseList();
      });
      QP.on('speedtest_phase', data => {
        if (!matches(data)) return;
        revision++;
        if (!isRunning) resetResults(data.peerId, data.peerName);
        if (data.baseline) baseline = data.baseline;
        startPhase(data.phase);
      });
      QP.on('speedtest_phase_completed', data => {
        if (!matches(data)) return;
        revision++;
        testId = data.testId || testId;
        stages = [...stages.filter(s => s.mode !== data.mode), data];
        if (data.baseline) baseline = data.baseline;
        liveUploadedBytes = liveDownloadedBytes = 0;
        liveUploadMbps = liveDownloadMbps = null;
        renderMeasurements(); renderStages(); renderPhaseList();
        remember({ ...data, mode: planMode, state: 'running', baseline, stages: [...stages] });
      });
      QP.on('speedtest_progress', data => {
        if (isRunning && matches(data)) { revision++; updateTelemetry(data); }
      });
      QP.on('speedtest_completed', data => {
        if (!matches(data)) return;
        revision++;
        const result = { ...data, state: 'completed' };
        showResult(result); remember(result);
        if (document.body?.dataset.page !== 'speedtest') QP.toast('Prueba completada.', 'ok');
      });
      QP.on('speedtest_error', data => {
        if (!matches(data)) return;
        revision++;
        const result = data.result || localResult();
        result.state = cancelIntent || cancelled(data.error || result.error) ? 'cancelled' : 'interrupted';
        result.error = data.error || result.error;
        showResult(result); remember(result);
      });
      QP.on('peer_disconnected', data => {
        if (isRunning && (data?.peerId === activePeerId || data?.id === activePeerId)) {
          revision++;
          const result = { ...localResult(), state: 'interrupted', error: 'El contacto se ha desconectado.' };
          showResult(result); remember(result);
        }
      });
    }
    updateEstimate(); renderHistory();
    if (document.body?.dataset.page === 'speedtest' || !document.readyState) syncStatus();
  }
  if (document.readyState && document.readyState !== 'loading') init();
  else document.addEventListener('DOMContentLoaded', init, { once: true });

  async function syncStatus() {
    const version = revision;
    try {
      updatePeerSelect(await (QP.getStatus ? QP.getStatus() : QP.api('/api/status')));
      const status = await QP.api('/api/speedtest/status');
      // A delayed snapshot must not overwrite newer websocket events or a local action.
      if (version !== revision) return;
      if (Array.isArray(status?.history)) {
        history.length = 0; history.push(...status.history.map(withTime)); renderHistory();
      }
      if (status?.isRunning && status.active) {
        const a = status.active;
        resetResults(a.peerId, a.peerName, a.mode);
        stages = a.stages || []; baseline = a.baseline;
        testedDuration = a.durationSeconds;
        restoreSettings();
        startPhase(a.phase);
        updateTelemetry({ ...a, direction: a.phase, uploadMbps: a.lastUploadMbps,
          downloadMbps: a.lastDownloadMbps, currentMbps: a.phase === 'Upload' ? a.lastUploadMbps : a.lastDownloadMbps,
          totalSeconds: a.durationSeconds });
        renderStages();
      } else if (status?.lastResult) {
        showResult({ ...status.lastResult, error: status.lastResult.error || status.error });
      } else if (status?.error) {
        showResult({ ...localResult(), state: 'interrupted', error: status.error });
      }
    } catch { QP.toast('No se pudo actualizar el estado de la prueba. Vuelve a abrir esta pantalla para reintentarlo.', 'warn'); }
  }

  function updatePeerSelect(status) {
    const select = el('speedTestPeerSelect');
    if (!select) return;
    const previous = select.value;
    select.replaceChildren();
    const empty = make('option', 'Selecciona un contacto…'); empty.value = ''; select.appendChild(empty);
    for (const peer of (status?.peers || []).filter(p => p.isTrusted)) {
      const option = make('option', (peer.name || 'Contacto') + (Number.isFinite(peer.ping) ? ' (' + peer.ping + ' ms)' : ''));
      option.value = peer.id; select.appendChild(option);
    }
    if ([...select.options].some(o => o.value === previous)) select.value = previous;
    updateReadiness();
  }

  function updateReadiness() {
    const select = el('speedTestPeerSelect');
    const option = [...(select?.options || [])].find(o => o.value && o.value === select.value);
    const hasContacts = [...(select?.options || [])].some(o => o.value);
    if (el('startSpeedTestBtn')) el('startSpeedTestBtn').disabled = isRunning || !option;
    const help = !hasContacts ? 'Añade un contacto de confianza en Inicio para hacer una prueba.' :
      !option && state !== 'idle' ? 'Elige un contacto para iniciar otra prueba.' : '';
    setText('speedTestStartHelp', help);
    hide('speedTestStartHelp', isRunning || !help);
    const changed = select?.value !== activePeerId || selectedMode() !== planMode || Number(el('speedTestDuration')?.value) !== testedDuration;
    setText('startSpeedTestBtn', state === 'idle' || changed ? 'Iniciar prueba' : 'Repetir prueba');
    if (state === 'idle') {
      setText('speedTestResultContext', option ? 'Este equipo ↔ ' + option.textContent.replace(/ \([\d.]+ ms\)$/, '') : '');
      setText('speedTestStatusNotice', option ? 'QuicNet conectará con el contacto si hace falta.' : !hasContacts ? 'Sin contactos disponibles' : 'Selecciona un contacto para empezar.');
    }
  }

  function updateEstimate() {
    const seconds = Number(el('speedTestDuration')?.value || 10) * modes(selectedMode()).length;
    setText('speedTestEstimate', seconds + ' segundos más la conexión y la latencia inicial.');
    updateReadiness();
    if (state === 'idle') { planMode = selectedMode(); renderPhaseList(); renderMeasurements(); }
  }

  function resetResults(peerId, name, mode) {
    activePeerId = peerId; peerName = name || ''; planMode = mode || selectedMode(); testId = null;
    testedDuration = Number(el('speedTestDuration')?.value);
    hide('speedTestLogLink', true);
    phase = ''; stages = []; baseline = null; cancelIntent = false;
    phaseElapsedSeconds = 0;
    liveUploadedBytes = liveDownloadedBytes = 0; liveUploadMbps = liveDownloadMbps = null;
    window.SpeedChart?.reset();
    hide('speedTestError', true);
    if (el('speedTestErrorDetails')) el('speedTestErrorDetails').open = false;
    setText('speedTestErrorTechnical', '');
    renderStages();
  }

  function setState(next) {
    const actionHadFocus = document.activeElement === el('startSpeedTestBtn') || document.activeElement === el('cancelSpeedTestBtn');
    editing = false;
    state = next; isRunning = next === 'connecting' || next === 'running';
    el('speedTestResults')?.setAttribute('data-state', next);
    el('speedTestLayout')?.setAttribute('data-state', next);
    placeActions();
    hide('startSpeedTestBtn', isRunning); hide('cancelSpeedTestBtn', !isRunning);
    for (const id of ['speedTestPeerSelect', 'speedTestDuration', 'speedTestMode']) if (el(id)) el(id).disabled = isRunning;
    if (el('cancelSpeedTestBtn')) el('cancelSpeedTestBtn').disabled = cancelIntent;
    setText('cancelSpeedTestBtn', cancelIntent ? 'Cancelando…' : 'Cancelar prueba');
    setText('speedTestActiveBadge', stateLabels[next]);
    setText('speedTestResultTitle', isRunning ? 'Mediciones en directo' : 'Resultado');
    setText('speedTestResultContext', peerName ? 'Este equipo ↔ ' + peerName : 'Conexión con el contacto seleccionado');
    updateReadiness();
    if (actionHadFocus) el(isRunning ? 'cancelSpeedTestBtn' : 'startSpeedTestBtn')?.focus();
    hide('speedTestProgress', !isRunning);
    if (!isRunning) setProgress(null);
  }

  async function startTest() {
    if (isRunning) return;
    const select = el('speedTestPeerSelect');
    const peerId = select?.value;
    if (!peerId) { QP.toast('Selecciona primero un contacto.', 'warn'); select?.focus(); return; }
    revision++;
    const request = ++requestVersion;
    const name = [...select.options].find(option => option.value === peerId)?.textContent?.replace(/ \([\d.]+ ms\)$/, '');
    resetResults(peerId, name);
    setState('connecting'); renderMeasurements(); renderPhaseList();
    setText('speedTestStatusNotice', 'Conectando con el contacto… Puedes cancelar la prueba.');
    setText('speedTestGaugeHelp', 'Preparando la conexión'); setProgress(null);
    try {
      const result = await QP.api('/api/speedtest/start', { method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ peerId, duration: parseInt(el('speedTestDuration')?.value || '10', 10), mode: el('speedTestMode')?.value || 'all' }) });
      if (!result.success) throw new Error(result.error || 'No se pudo iniciar la prueba.');
    } catch (error) {
      if (request !== requestVersion || !isRunning || cancelIntent) return;
      revision++;
      const result = { ...localResult(), state: phase ? 'interrupted' : 'error', error: error.message };
      showResult(result);
      if (phase || stages.length) remember(result);
    }
  }

  async function cancelTest() {
    if (!isRunning || cancelIntent) return;
    const peerId = activePeerId, request = requestVersion;
    cancelIntent = true; revision++; setState(state);
    try {
      const response = await QP.api('/api/speedtest/cancel', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ peerId }) });
      if (response?.success === false) throw new Error(response.error);
      if (request !== requestVersion || !isRunning) return;
      const result = { ...localResult(), state: 'cancelled', error: 'Prueba cancelada' };
      showResult(result); remember(result);
    } catch {
      if (request !== requestVersion || !isRunning) return;
      cancelIntent = false; setState(state);
      QP.toast('No se pudo cancelar la prueba. Vuelve a intentarlo.', 'error');
    }
  }

  function startPhase(next) {
    if (phase !== next) {
      phase = next; liveUploadedBytes = liveDownloadedBytes = 0;
      phaseElapsedSeconds = 0;
      liveUploadMbps = liveDownloadMbps = null; setProgress(null);
    }
    setState('running');
    const order = modes(planMode);
    if (order.includes(next)) setText('speedTestResultTitle', (order.indexOf(next)+1) + ' de ' + order.length + ' · ' +
      ({Download:'Bajada',Upload:'Subida',Both:'Simultánea'})[next]);
    setText('speedTestStatusNotice', next === 'Latencia en reposo' ? 'Midiendo la latencia inicial…' : 'Midiendo ' + (labels[next] || next).toLowerCase());
    setText('speedTestGaugeHelp', labels[next] || next);
    renderMeasurements(); renderStages(); renderPhaseList();
  }

  function setProgress(percent) {
    if (el('speedTestBarFill')) el('speedTestBarFill').style.width = (percent ?? 0) + '%';
    const bar = el('speedTestProgressBar');
    if (percent == null) bar?.removeAttribute('aria-valuenow');
    else bar?.setAttribute('aria-valuenow', String(Math.round(percent)));
  }

  function updateTelemetry(data) {
    const current = Number.isFinite(data.currentMbps) ? data.currentMbps : null;
    if (data.direction === 'Upload') {
      liveUploadedBytes = Number(data.bytesTransferred ?? data.bytesUploaded ?? 0);
      liveUploadMbps = data.uploadMbps ?? current;
    } else if (data.direction === 'Download') {
      liveDownloadedBytes = Number(data.bytesTransferred ?? data.bytesDownloaded ?? 0);
      liveDownloadMbps = data.downloadMbps ?? current;
    } else if (phase === 'Both') {
      liveUploadedBytes = Number(data.bytesUploaded || 0); liveDownloadedBytes = Number(data.bytesDownloaded || 0);
      liveUploadMbps = data.uploadMbps ?? null; liveDownloadMbps = data.downloadMbps ?? null;
    }
    renderMeasurements();
    if (phase !== 'Latencia en reposo') {
      setText('speedTestMetricRtt', ms(data.rttMs));
      setText('speedTestRttHelp', 'Durante: ' + (labels[phase] || phase));
      if (Number.isFinite(data.totalSeconds) && data.totalSeconds > 0 && Number.isFinite(data.elapsedSeconds)) {
        // Upload progress comes from the remote receiver; download progress is
        // local. Their independent clocks and delivery delays must not rewind
        // the phase when both streams report alternately.
        phaseElapsedSeconds = Math.max(phaseElapsedSeconds, data.elapsedSeconds);
        const elapsed = Math.min(data.totalSeconds, phaseElapsedSeconds);
        const index = modes(planMode).indexOf(phase) + 1;
        setText('speedTestGaugeHelp', (labels[phase] || phase) + ' · fase ' + index + ' de ' + modes(planMode).length + ' · ' + elapsed.toFixed(1) + ' / ' + data.totalSeconds + ' s');
        setProgress(100 * elapsed / data.totalSeconds);
        const at = elapsed / data.totalSeconds;
        if (data.direction !== 'Upload') window.SpeedChart?.add(phase, 'Download', at, liveDownloadMbps);
        if (data.direction !== 'Download') window.SpeedChart?.add(phase, 'Upload', at, liveUploadMbps);
      }
    }
    renderChart();
  }

  // Only completed stages provide final rates. A plan summary may contain zero placeholders.
  function rateFor(results, direction) {
    return results.find(s => s.mode === direction) || results.find(s => s.mode === 'Both');
  }

  function renderMeasurements() {
    const compare = el('speedComparison');
    const both = stages.find(s => s.mode === 'Both');
    if (compare) {
      compare.hidden = !both || stages.length === 1 || isRunning;
      if (!compare.hidden) compare.replaceChildren(make('strong','En simultáneo'),
        make('span','Bajada · '+speed(both.downloadMbps)),make('span','Subida · '+speed(both.uploadMbps)));
    }
    for (const [direction, live] of [['Download', liveDownloadMbps], ['Upload', liveUploadMbps]]) {
      const stage = rateFor(stages, direction);
      const included = modes(planMode).some(mode => mode === direction || mode === 'Both');
      const value = isRunning && phase === 'Both' && live == null ? 'Midiendo…' : isRunning && live != null ? speed(live) : stage ? speed(direction === 'Download' ? stage.downloadMbps : stage.uploadMbps) : !included ? 'No incluida' : state === 'idle' ? '—' : isRunning ? 'Pendiente' : 'Sin resultado';
      const metric = el('speedTestMetric' + direction);
      if (metric.textContent !== value) {
        if (value.endsWith(' Mbps')) metric.replaceChildren(value.slice(0, -5), make('span', ' Mbps', 'speed-rate-unit'));
        else metric.textContent = value;
      }
      metric.setAttribute('data-measured', String(value.endsWith(' Mbps')));
      el('speedTestRate' + direction)?.setAttribute('data-included', String(included));
      el('speedTestRate' + direction)?.setAttribute('data-live', String(isRunning && (phase === direction || phase === 'Both')));
      metric.setAttribute('data-empty', String(value === '—'));
      metric.setAttribute('aria-label', (direction === 'Download' ? 'Bajada: ' : 'Subida: ') + (value === '—' ? 'sin medir' : value));
      const simultaneous = stages.find(s => s.mode === 'Both');
      const comparison = simultaneous && stage !== simultaneous ? 'Por separado' : '';
      setText('speedTest' + direction + 'Help', isRunning && live != null ? 'En directo · ' + (labels[phase] || phase) :
        stage ? comparison || labels[stage.mode] : direction === 'Download' ? 'Recibir en este equipo' : 'Enviar desde este equipo');
    }
    setText('speedTestMetricIdleRtt', baseline ? ms(baseline.rttAverageMs) : state === 'idle' ? '—' : isRunning ? 'Pendiente' : 'Sin resultado');
    const last = stages.at(-1);
    setText('speedTestMetricRtt', last ? ms(last.quality?.rttAverageMs) : state === 'idle' ? '—' : isRunning ? 'Pendiente' : 'Sin resultado');
    setText('speedTestRttHelp', last ? 'Durante: ' + labels[last.mode] : 'Tiempo de ida y vuelta');
    const total = stages.reduce((sum, s) => sum + (s.totalBytes || 0), 0) + (isRunning ? liveUploadedBytes + liveDownloadedBytes : 0);
    setText('speedTestMetricBytes', stages.length || isRunning ? bytes(total) : '—');
    renderChart();
  }

  function renderChart() {
    window.SpeedChart?.render(modes(planMode), stages, isRunning || stages.length > 0);
  }

  function renderPhaseList() {
    const host = el('speedTestPhaseList'); if (!host) return;
    host.replaceChildren();
    const list = ['Latencia en reposo', ...modes(planMode)];
    let markedIncomplete = false;
    for (const mode of list) {
      const done = mode === 'Latencia en reposo' ? !!baseline : stages.some(s => s.mode === mode);
      let label = done ? 'Completada' : 'Pendiente', kind = done ? 'completed' : 'pending';
      if (!done && isRunning && phase === mode) { label = 'En curso'; kind = 'running'; }
      else if (!done && !isRunning && state !== 'idle') {
        if (!markedIncomplete) { label = state === 'cancelled' ? 'Cancelada' : state === 'error' ? 'Sin iniciar' : 'Sin completar'; kind = state; }
        markedIncomplete = true;
      }
      const item = make('li', null, 'speed-phase ' + kind);
      if (kind === 'running') item.setAttribute('aria-current', 'step');
      const name = mode === 'Latencia en reposo' ? 'Latencia inicial' :
        (list.indexOf(mode) + '. ' + (mode === 'Both' ? 'Simultánea' : labels[mode]));
      item.append(make('span', name), make('strong', label, done || kind === 'pending' ? 'sr-only' : ''));
      host.appendChild(item);
    }
  }

  // The result and the history report use the same phase order and units.
  function renderComparison(host, idle, results, waiting) {
    const phases = [];
    if (idle) phases.push({ mode: 'Idle', quality: idle });
    phases.push(...results);
    if (!phases.length) {
      host.replaceChildren(make('p', waiting ? 'Pendiente de medir.' : 'Sin mediciones disponibles.', 'speed-help'));
      return;
    }
    const names = { Idle: 'En reposo', Download: 'Solo bajada', Upload: 'Solo subida', Both: 'Simultánea' };
    const previous = host.querySelector?.('select');
    const selected = previous && !previous.hidden && phases.some(p => p.mode === previous.value)
      ? previous.value : (results[0] || phases[0]).mode;
    const picker = make('select', null, 'select speed-phase-picker');
    picker.setAttribute('aria-label', 'Fase de la prueba');
    picker.hidden = phases.length === 1;
    const table = make('table', null, 'speed-matrix');
    table.append(make('caption', 'Mediciones por fase', 'sr-only'));
    const head = make('thead'), headings = make('tr');
    const column = make('th', 'Medición');
    column.setAttribute('scope', 'col');
    headings.append(column);
    const cells = [];
    function addCell(row, cell, mode) {
      cell.setAttribute('data-mode', mode);
      cells.push({ mode, cell });
      row.append(cell);
    }
    for (const {mode} of phases) {
      const option = make('option', names[mode] || mode);
      option.value = mode;
      picker.append(option);
      const heading = make('th', names[mode] || mode);
      heading.setAttribute('scope', 'col');
      addCell(headings, heading, mode);
    }
    head.append(headings);
    table.append(head);
    function showPhase() {
      for (const {mode, cell} of cells) cell.classList.toggle('other-phase', mode !== picker.value);
    }
    picker.value = selected;
    picker.addEventListener('change', showPhase);
    const missing = 'No disponible';
    function group(rows) {
      const body = make('tbody');
      for (const [label, format, kind] of rows) {
        const values = phases.map(p => format(p, p.quality));
        if (values.every(v => v === null)) continue;
        const row = make('tr', null, kind);
        const title = make('th', label);
        title.setAttribute('scope', 'row');
        row.append(title);
        values.forEach((value, i) => {
          const cell = make('td', value ?? '—', value === null ? 'not-applicable' : '');
          if (value === null) cell.setAttribute('aria-label', 'No se aplica');
          addCell(row, cell, phases[i].mode);
        });
        body.append(row);
      }
      table.append(body);
    }
    if (results.length) group([
      ['Bajada', p => ['Download','Both'].includes(p.mode) ? speed(p.downloadMbps) : null, 'rate-down'],
      ['Subida', p => ['Upload','Both'].includes(p.mode) ? speed(p.uploadMbps) : null, 'rate-up'],
      ['Datos transferidos', p => p.mode === 'Idle' ? null : Number.isFinite(p.totalBytes) ? bytes(p.totalBytes) : missing],
      ['Duración', p => p.mode === 'Idle' ? null : Number.isFinite(p.durationSeconds) ? p.durationSeconds + ' s' : missing]
    ]);
    group([
      ['Latencia media', (_, q) => ms(q?.rttAverageMs)],
      ['RTT mínimo', (_, q) => ms(q?.rttMinMs)],
      ['RTT máximo', (_, q) => ms(q?.rttMaxMs)],
      ['Jitter', (_, q) => ms(q?.jitterMs)]
    ]);
    group([
      ['Sondas sin respuesta', (_, q) => Number.isFinite(q?.lossPercent) ? q.lossPercent.toFixed(2) + '%' : missing],
      ['Sondas respondidas', (_, q) => Number.isFinite(q?.received) && Number.isFinite(q?.sent) ? q.received + '/' + q.sent : missing],
      ['Fallos de envío', (_, q) => q?.sendFailures ?? missing],
      ['Método', (_, q) => q?.method || missing]
    ]);
    showPhase();
    const refocus = previous && previous === document.activeElement;
    host.replaceChildren(picker, table);
    if (refocus) picker.focus({preventScroll:true});
  }

  function renderStages() {
    const host = el('speedTestPhaseResults');
    if (host) renderComparison(host, baseline, stages, isRunning || state === 'idle');
  }

  function completedStages(data) {
    if (Array.isArray(data.stages)) return data.stages;
    return data.state === 'completed' && data.mode !== 'All' ? [data] : [];
  }

  function localResult() {
    return { testId, peerId: activePeerId, peerName, mode: planMode, baseline, stages: [...stages] };
  }

  function showResult(data) {
    if (data.testId && data.testId !== testId && !isRunning) testedDuration = 0;
    activePeerId = data.peerId; peerName = data.peerName || peerName; testId = data.testId || testId;
    planMode = data.mode || planMode;
    stages = completedStages(data); baseline = data.baseline;
    liveUploadMbps = liveDownloadMbps = null; liveUploadedBytes = liveDownloadedBytes = 0;
    const next = cancelled(data.error) || data.state === 'cancelled' ? 'cancelled' : data.state === 'error' ? 'error' : data.state === 'interrupted' || data.error ? 'interrupted' : 'completed';
    setState(next);
    const partial = next !== 'completed';
    setText('speedTestStatusNotice', partial ? (stages.length ? 'Resultados parciales · ' : 'Sin resultados de velocidad · ') + stages.length + ' de ' + modes(planMode).length + ' fases completadas.' : labels[planMode] + ' · ' + stages.length + ' de ' + modes(planMode).length + ' fases de velocidad');
    hide('speedTestError', !partial || next === 'cancelled');
    if (next === 'cancelled') setText('speedTestStatusNotice', 'Prueba cancelada. ' + (stages.length ? 'Se conservan las fases completadas (' + stages.length + ').' : 'No se ha completado ninguna fase de velocidad.'));
    setText('speedTestErrorTitle', next === 'error' ? 'No se pudo iniciar la prueba' : 'La prueba se ha interrumpido');
    setText('speedTestErrorMessage', 'Comprueba que el contacto esté disponible y vuelve a intentarlo.');
    setText('speedTestErrorTechnical', data.error || 'No se recibió un diagnóstico técnico.');
    renderMeasurements(); renderStages(); renderPhaseList();
    hide('speedTestLogLink', !testId && !partial);
    setText('speedTestLogLink', testId ? 'Ver prueba en el registro' : 'Ver eventos de velocidad');
    if (!testedDuration) testedDuration = Math.round(stages[0]?.durationSeconds) || 10;
    restoreSettings();
  }

  function restoreSettings() {
    const select = el('speedTestPeerSelect');
    if (select) select.value = [...select.options].some(o => o.value === activePeerId) ? activePeerId : '';
    if (el('speedTestMode')) el('speedTestMode').value = planMode.toLowerCase();
    const duration = el('speedTestDuration');
    if (duration && [...duration.options].some(o => Number(o.value) === testedDuration)) duration.value = String(testedDuration);
    updateEstimate();
  }

  function withTime(data) {
    return { ...data, time: data.time || (data.startedAt ? new Date(data.startedAt) : new Date()).toLocaleTimeString('es-ES', { hour12: false }) };
  }
  function remember(data) {
    const index = data.testId ? history.findIndex(item => item.testId === data.testId) : -1;
    if (index >= 0) history[index] = withTime({ ...history[index], ...data });
    else history.unshift(withTime(data));
    if (history.length > 50) history.length = 50;
    renderHistory();
  }

  function renderHistory() {
    el('speedTestHistory')?.setAttribute('data-empty', String(history.length === 0));
    setText('speedTestHistoryCount', String(history.length));
    if (el('clearSpeedTestHistoryBtn')) el('clearSpeedTestHistoryBtn').disabled = clearingHistory || !history.length;
    setText('clearSpeedTestHistoryBtn', clearingHistory ? 'Limpiando…' : 'Limpiar historial');
    const host = el('speedTestHistoryBody'); if (!host) return;
    host.replaceChildren();
    if (!history.length) {
      const row = make('tr'), cell = make('td', 'Todavía no has realizado ninguna prueba.', 'empty-cell');
      cell.colSpan = 5; row.appendChild(cell); host.appendChild(row); return;
    }
    for (const item of history) {
      const results = completedStages(item), row = make('tr');
      const terminal = item.state !== 'running';
      const values = [['Hora', item.time], ['Contacto', item.peerName || 'Contacto']];
      for (const direction of ['Download', 'Upload']) {
        const result = rateFor(results, direction);
        const value = result ? speed(direction === 'Download' ? result.downloadMbps : result.uploadMbps) : modes(item.mode).some(m => m === direction || m === 'Both') ? terminal ? 'Sin resultado' : 'Pendiente' : 'No incluida';
        values.push([direction === 'Download' ? 'Bajada' : 'Subida', value]);
      }
      for (const [label, value] of values) {
        const cell = make('td', value); cell.setAttribute('data-label', label); row.appendChild(cell);
      }
      const cell = make('td'); cell.setAttribute('data-label', 'Estado y fases');
      const details = make('button', null, 'speed-history-details');
      details.type = 'button';
      details.setAttribute('aria-haspopup','dialog');
      const label = cancelled(item.error) ? 'Cancelada' : stateLabels[item.state] || 'Completada';
      details.setAttribute('data-state', cancelled(item.error) ? 'cancelled' : item.state);
      details.textContent = label + ' · ' + results.length + ' de ' + modes(item.mode).length + ' fases';
      details.setAttribute('aria-label','Ver detalle de ' + (item.peerName || 'la prueba') + ' · ' + item.time + ' · ' + label);
      details.addEventListener('click', () => showHistory(item, results, details));
      cell.appendChild(details); row.appendChild(cell); host.appendChild(row);
    }
  }

  function showHistory(item, results, opener) {
    const panel = make('dialog',null,'speed-report');
    panel.setAttribute('aria-labelledby','speedReportTitle');
    const head = make('header', null, 'speed-report-head');
    const identity = make('div');
    const title = make('h2', item.peerName || 'Resultado');
    title.id = 'speedReportTitle';
    title.title = title.textContent;
    const state = cancelled(item.error) ? 'cancelled' : item.state || 'completed';
    const status = make('span', stateLabels[state] || 'Completada', 'speed-state');
    status.setAttribute('data-state', state);
    const metadata = make('div', null, 'speed-report-meta');
    metadata.append(status, make('span', [item.time, labels[item.mode] || item.mode].filter(Boolean).join(' · ')));
    identity.append(title, metadata);
    const close = QP.closeButton(() => panel.close());
    head.append(identity, close);
    const content = make('div', null, 'speed-report-content');
    content.tabIndex = 0;
    content.setAttribute('role', 'region');
    content.setAttribute('aria-label', 'Mediciones y diagnóstico');
    if (state !== 'completed') {
      const count = results.length + ' de ' + modes(item.mode).length;
      content.append(make('p', 'Fases de velocidad completadas · ' + count, 'speed-help'));
    }
    const metrics = make('div', null, 'speed-report-data');
    renderComparison(metrics, item.baseline, results, false);
    content.append(metrics);
    if (item.error) {
      const error = make('details', null, 'disclosure speed-method-help');
      error.append(make('summary', state === 'cancelled' ? 'Detalle de la cancelación' : 'Detalle de la interrupción'), make('pre', item.error));
      content.append(error);
    }
    const help = document.querySelector('.speed-details .speed-method-help').cloneNode(true);
    help.open = false;
    content.append(help);
    panel.append(head, content);
    if (item.testId) {
      const footer = make('footer');
      const link = make('button', 'Ver prueba en el registro', 'btn sm ghost');
      link.type = 'button';
      link.onclick = () => { panel.close(); openLog(item.testId); };
      footer.append(link);
      panel.append(footer);
    }
    panel.onclose = () => {
      panel.remove();
      if (opener.isConnected && QP.currentPage === 'speedtest') opener.focus({preventScroll:true});
    };
    document.body.append(panel);
    panel.showModal();
    close.focus({preventScroll:true});
  }
})();
