// «¿Por qué no conecta?»: en qué etapa se queda un contacto, las causas más probables y los datos técnicos.
(() => {
  const marks = {ok: ['✓', 'Superada'], failed: ['✕', 'Aquí se queda'], waiting: ['…', 'En curso'], pending: ['', 'Pendiente']};
  let dialog, body, subtitle, copyButton, certHash, report, timer, request = 0;

  const time = utc => new Date(utc).toLocaleTimeString('es', {hour: '2-digit', minute: '2-digit', second: '2-digit'});
  // The report is meant to be shared: keep which network each address is in, not the address itself.
  const masked = text => String(text)
    .replace(/\b(\d{1,3}\.\d{1,3})\.\d{1,3}\.\d{1,3}\b/g, '$1.x.x')
    .replace(/(?<![\w:])(?:[0-9a-f]{0,4}:){3,7}[0-9a-f]{0,4}(?![\w])/gi, '[IPv6]');

  function reportText() {
    return masked([
      `QuicNet · ¿Por qué no conecta? · ${new Date().toLocaleString('es')}`,
      report.summary, '',
      ...report.stages.map(stage => `[${marks[stage.status]?.[1] || stage.status}] ${stage.title}: ${stage.detail}`), '',
      ...report.causes.flatMap(cause => [`${cause.likelihood}: ${cause.title}`, `  ${cause.why}`, `  Qué hacer: ${cause.action}`]), '',
      ...report.facts, '',
      ...report.log.map(line => `${time(line.utc)} ${line.text}`)
    ].join('\n'));
  }

  function section(title, ...content) {
    const node = QP.el('section', 'diagnosis-section');
    node.append(QP.el('h3', '', title), ...content);
    return node;
  }

  function render() {
    const details = body.querySelector('details');
    const expanded = details?.open === true;
    const focused = details?.contains(document.activeElement);

    const summary = QP.el('p', 'diagnosis-summary', report.summary);
    summary.dataset.state = report.state;
    summary.setAttribute('role', 'status');

    const stages = QP.el('ol', 'diagnosis-stages');
    for (const stage of report.stages) {
      const item = QP.el('li');
      item.dataset.status = stage.status;
      const mark = QP.el('span', 'diagnosis-mark', marks[stage.status]?.[0] || '');
      mark.setAttribute('role', 'img');
      mark.setAttribute('aria-label', marks[stage.status]?.[1] || stage.status);
      const copy = QP.el('div');
      copy.append(QP.el('strong', '', stage.title), QP.el('p', '', stage.detail));
      item.append(mark, copy);
      stages.append(item);
    }

    const causes = QP.el('ul', 'diagnosis-causes');
    for (const cause of report.causes) {
      const item = QP.el('li');
      const heading = QP.el('div', 'diagnosis-cause-title');
      heading.append(QP.el('strong', '', cause.title), QP.el('span', 'badge', cause.likelihood));
      const action = QP.el('p', 'diagnosis-action');
      action.append(QP.el('b', '', 'Qué hacer: '), cause.action);
      item.append(heading, QP.el('p', '', cause.why), action);
      causes.append(item);
    }

    const technical = QP.el('details', 'disclosure diagnosis-technical');
    technical.open = expanded;
    const facts = QP.el('ul', 'diagnosis-facts');
    report.facts.forEach(fact => facts.append(QP.el('li', '', fact)));
    const log = QP.el('ol', 'diagnosis-log');
    for (const line of report.log) {
      const item = QP.el('li');
      item.append(QP.el('time', 'tabular', time(line.utc)), QP.el('span', '', line.text));
      log.append(item);
    }
    technical.append(QP.el('summary', '', 'Datos técnicos'), facts,
      report.log.length ? log : QP.el('p', 'muted', 'Sin sucesos desde que se abrió la aplicación.'));

    body.replaceChildren(summary,
      ...(report.causes.length ? [section('Causas más probables', causes)] : []),
      section('Hasta dónde llega', stages),
      technical);
    if (focused) technical.querySelector('summary').focus({preventScroll: true});
    copyButton.disabled = false;
  }

  async function refresh() {
    clearTimeout(timer);
    const current = ++request;
    try {
      const next = await QP.api('/api/diagnostics/connection?certHash=' + encodeURIComponent(certHash));
      if (current !== request || !dialog.open) return;
      report = next;
      render();
    } catch (error) {
      if (current !== request || !dialog.open) return;
      if (!report) body.replaceChildren(QP.el('p', 'diagnosis-summary', 'No se pudo comprobar la conexión. ' + error.message));
    }
    timer = setTimeout(refresh, 3000);
  }

  function create() {
    dialog = QP.el('dialog', 'connection-diagnosis');
    dialog.id = 'connectionDiagnosis';
    dialog.setAttribute('aria-labelledby', 'connectionDiagnosisTitle');
    const header = QP.el('header');
    const title = QP.el('h2', '', '¿Por qué no conecta?');
    title.id = 'connectionDiagnosisTitle';
    subtitle = QP.el('p', 'muted');
    header.append(title, subtitle);
    body = QP.el('div', 'diagnosis-body');
    const actions = QP.el('div', 'dialog-actions');
    copyButton = QP.button('Copiar informe', '', () => QP.copy(reportText()));
    copyButton.title = 'Las direcciones IP se copian recortadas.';
    const close = QP.button('Cerrar', 'primary', () => dialog.close());
    actions.append(copyButton, close);
    dialog.append(header, body, actions);
    dialog.addEventListener('close', () => { request++; clearTimeout(timer); });
    document.body.append(dialog);
  }

  // «Tu red»: lo que se ha comprobado que impide conectar, con lo que puede hacer el usuario.
  let network, networkBody, networkCheck, problems = [], networkTimer;

  function adviceList(items) {
    const list = QP.el('ul', 'diagnosis-causes');
    for (const problem of items) {
      const item = QP.el('li');
      const action = QP.el('p', 'diagnosis-action');
      action.append(QP.el('b', '', 'Qué hacer: '), problem.action);
      item.append(QP.el('strong', '', problem.title), QP.el('p', '', problem.why), action);
      list.append(item);
    }
    return list;
  }

  function renderNetwork(status) {
    problems = status?.wan?.problems || [];
    const alert = document.getElementById('networkAlert');
    if (!alert) return;
    alert.classList.toggle('hidden', !problems.length);
    if (problems.length) QP.setText('networkAlertTitle', problems[0].title + (problems.length > 1 ? ` · y ${problems.length - 1} más` : ''));
    if (network?.open) networkBody.replaceChildren(problems.length ? adviceList(problems)
      : QP.el('p', 'diagnosis-summary', 'Ya no se detecta ningún bloqueo en tu red.'));
    clearTimeout(networkTimer);
    // Solo mientras el aviso está a la vista: así desaparece cuando la red vuelve a funcionar.
    if (problems.length) networkTimer = setTimeout(() => {
      if (document.visibilityState === 'visible') void checkNetwork().catch(() => {});
      else renderNetwork(QP.state.status);
    }, 30000);
  }

  async function checkNetwork() {
    await QP.api('/api/diagnostics/network', {method: 'POST'});
    renderNetwork(await QP.getStatus(true));
  }

  function openNetwork() {
    if (!network) {
      network = QP.el('dialog', 'connection-diagnosis');
      network.id = 'networkProblems';
      network.setAttribute('aria-labelledby', 'networkProblemsTitle');
      const header = QP.el('header');
      const title = QP.el('h2', '', 'Qué pasa en tu red');
      title.id = 'networkProblemsTitle';
      header.append(title, QP.el('p', 'muted', 'Esto es lo que impide conectar directamente desde aquí.'));
      networkBody = QP.el('div', 'diagnosis-body');
      networkBody.setAttribute('role', 'status');
      const actions = QP.el('div', 'dialog-actions');
      networkCheck = QP.button('Comprobar otra vez', '', async () => {
        networkCheck.disabled = true;
        networkCheck.textContent = 'Comprobando…';
        try { await checkNetwork(); }
        catch (error) { QP.toast(error.message, 'error'); }
        finally { networkCheck.disabled = false; networkCheck.textContent = 'Comprobar otra vez'; }
      });
      const close = QP.button('Cerrar', 'primary', () => network.close());
      actions.append(networkCheck, close);
      network.append(header, networkBody, actions);
      document.body.append(network);
    }
    network.showModal();
    renderNetwork(QP.state.status);
  }

  document.addEventListener('DOMContentLoaded', () => {
    document.getElementById('networkAlertOpen')?.addEventListener('click', openNetwork);
    QP.on('status_updated', renderNetwork);
    renderNetwork(QP.state.status);
  });

  QP.connectionDiagnosis = {
    open(contact) {
      if (!dialog) create();
      certHash = contact.certHash;
      report = null;
      subtitle.textContent = contact.name || 'Contacto';
      copyButton.disabled = true;
      body.replaceChildren(QP.el('p', 'muted', 'Comprobando…'));
      if (!dialog.open) dialog.showModal();
      refresh();
    }
  };
})();
