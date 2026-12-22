(() => {
  const states = {
    mapped: ['Puerto de escucha mapeado', 'active'],
    unavailable: ['Puerto de escucha sin mapeo', 'error'],
    checking: ['Buscando un método de apertura…', 'pending'],
    disabled: ['Apertura desactivada', 'inactive'],
    'wan-off': ['WAN desactivada', 'inactive'],
    'permission-required': ['Falta permiso de red local', 'inactive']
  };
  const outcomes = { mapped: 'Mapeo concedido', failed: 'Sin mapeo', timeout: 'Tiempo de espera agotado' };
  const protocols = { pcp: 'PCP', natpmp: 'NAT-PMP', upnp: 'UPnP' };
  const dates = new Intl.DateTimeFormat('es', { dateStyle: 'short', timeStyle: 'medium' });

  function time(value) {
    return Object.assign(QP.el('time', '', dates.format(new Date(value))), { dateTime: value });
  }

  function init() {
    const get = id => document.getElementById(id);
    const form = get('routerPortsForm');
    if (!form) return;
    const mode = get('routerPortsMode');
    const apply = get('applyRouterPorts');
    const retry = get('retryRouterPorts');
    const state = get('routerPortsState');
    const feedback = get('routerPortsFeedback');
    const listener = get('routerPortsListener');
    const leases = get('routerPortsLeases');
    const empty = get('routerPortsEmpty');
    const attempts = { pcp: get('routerPortsPcp'), natpmp: get('routerPortsNatPmp'), upnp: get('routerPortsUpnp') };
    let current = null;
    let draft = null;
    let saving = false;

    function renderControls() {
      mode.disabled = !current || saving;
      const help = get('routerPortsHelp');
      const descriptions = {
        automatic:'Recomendado. Prueba PCP, NAT-PMP y UPnP en ese orden.',
        pcp:'Usa PCP si tu router lo admite y quieres evitar los métodos alternativos.',
        natpmp:'Para routers que admiten NAT-PMP y no responden a PCP.',
        upnp:'Elige UPnP si es el método de apertura disponible en tu router.',
        disabled:'QuicNet dejará de pedir al router que abra puertos. Puede costar más establecer una conexión directa.'
      };
      if (help) help.textContent = (descriptions[mode.value] || descriptions.automatic) +
        (draft ? ' Al guardar podrían interrumpirse las conexiones directas.' : '');
      apply.disabled = !current || saving || !draft || draft === current.mode;
      retry.disabled = saving || current?.state !== 'unavailable' || (draft !== null && draft !== current.mode);
    }

    function render(status) {
      current = status?.directNetwork?.routerPorts ?? null;
      if (!current) {
        renderControls();
        return;
      }
      if (draft === current.mode) draft = null;
      mode.value = draft ?? current.mode;
      const [label, tone] = states[current.state] ?? ['Estado desconocido', 'inactive'];
      if (state.textContent !== label) state.textContent = label;
      state.dataset.state = tone;
      listener.hidden = !current.listenerPort;
      listener.textContent = current.listenerPort ? 'Escucha local UDP · ' + current.listenerPort : '';
      leases.replaceChildren();
      for (const lease of current.leases) {
        const purpose = lease.purpose === 'listener' ? 'Escucha' : 'Túnel';
        const protocol = Object.values(protocols).find(name => lease.protocol.startsWith(name)) ?? lease.protocol;
        const title = QP.el('p', 'router-ports-lease-title', purpose + ' · ' + protocol);
        const ports = QP.el('p', 'router-ports-note router-ports-lease-data',
          'UDP local ' + lease.internalPort + ' → externo ' + lease.externalPort);
        const expiry = QP.el('p', 'router-ports-note router-ports-lease-data',
          lease.expiresAt ? 'Vencimiento estimado · ' : 'Sin caducidad informada');
        if (lease.expiresAt) expiry.append(time(lease.expiresAt));
        const row = QP.el('li');
        row.append(title, ports);
        if (lease.externalAddress) row.append(QP.el('p', 'router-ports-note router-ports-lease-data',
          'Dirección externa · ' + lease.externalAddress));
        row.append(expiry);
        leases.append(row);
      }
      leases.hidden = current.leases.length === 0;
      empty.hidden = !leases.hidden;
      empty.textContent = 'QuicNet no tiene mapeos UDP activos.';
      for (const [key, target] of Object.entries(attempts)) {
        const attempt = current.attempts.find(item => item.protocol.startsWith(protocols[key]));
        if (attempt) {
          target.textContent = (outcomes[attempt.outcome] ?? 'Resultado desconocido') + ' · ';
          target.append(time(attempt.timestamp));
        } else {
          target.textContent = current.mode === 'automatic' || current.mode === key ? 'Sin intentos registrados' : 'Fuera del método seleccionado';
        }
      }
      renderControls();
    }

    async function submit(modeToSave) {
      saving = true;
      renderControls();
      feedback.dataset.state = 'pending';
      feedback.textContent = modeToSave ? 'Guardando método…' : 'Solicitando apertura al router…';
      try {
        await QP.api('/api/wan/router-ports' + (modeToSave ? '' : '/retry'), {
          method: 'POST',
          ...(modeToSave && { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ mode: modeToSave }) })
        });
        try {
          render(await QP.getStatus(true));
          feedback.textContent = modeToSave ? 'Método guardado.' : 'Comprobación actualizada.';
        } catch {
          feedback.textContent = 'Solicitud completada. Esperando el estado de QuicNet.';
        }
      } catch (error) {
        feedback.dataset.state = 'error';
        feedback.textContent = error.message;
      } finally {
        saving = false;
        renderControls();
      }
    }

    get('showRouterPorts').addEventListener('click', () => {
      const title = get('routerPortsTitle');
      title.focus({ preventScroll: true });
      title.scrollIntoView({ block: 'start' });
    });
    mode.addEventListener('change', () => {
      draft = mode.value === current?.mode ? null : mode.value;
      feedback.textContent = '';
      renderControls();
    });
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (!apply.disabled) void submit(draft);
    });
    retry.addEventListener('click', () => {
      if (!retry.disabled) void submit(null);
    });
    QP.on('status_updated', render);
    render(QP.state.status);
  }
  if (document.readyState && document.readyState !== 'loading') init();
  else document.addEventListener('DOMContentLoaded', init, { once: true });
})();
