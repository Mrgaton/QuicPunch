(() => {
  const states = {
    mapped: ['Puerto abierto', 'active'],
    unavailable: ['El router no abre el puerto', 'error'],
    checking: ['Pidiendo el puerto al router…', 'pending'],
    disabled: ['Apertura desactivada', 'inactive'],
    'wan-off': ['WAN desactivada', 'inactive'],
    'permission-required': ['Falta permiso de red local', 'inactive']
  };
  const outcomes = { mapped: ['Concedido', 'active'], failed: ['Rechazado o no disponible', 'inactive'], timeout: ['Sin respuesta', 'inactive'] };
  const protocols = { pcp: 'PCP', natpmp: 'NAT-PMP', upnp: 'UPnP' };
  const routerErrors = {
    606: 'El router no autoriza a este dispositivo a abrir puertos',
    718: 'El router ya tiene ese puerto asignado a otro dispositivo',
    725: 'El router solo admite aperturas permanentes, que QuicNet no pide',
    728: 'El router no tiene sitio para más puertos',
    729: 'El puerto choca con otra regla del router'
  };

  // The mappers report in English; this says in plain words what the router did.
  function reason(detail) {
    if (!detail) return '';
    if (detail.startsWith('No UPnP IGD responded')) return 'No se ha encontrado el router. Comprueba que tenga UPnP activado y que el cortafuegos de este dispositivo no descarte su respuesta.';
    if (detail.startsWith('Gateway did not respond')) return 'El router no contesta a este método.';
    if (detail.includes('timed out or was cancelled')) return 'El router no ha contestado a tiempo.';
    const code = detail.match(/HTTP \d+; (\d{3})\b/)?.[1];
    if (code) return (routerErrors[code] ?? 'El router ha rechazado la petición') + ' (error ' + code + ').';
    return detail;
  }
  const dates = new Intl.DateTimeFormat('es', { dateStyle: 'short', timeStyle: 'medium' });
  const hours = new Intl.DateTimeFormat('es', { timeStyle: 'short' });

  function time(value) {
    const date = new Date(value);
    const today = date.toDateString() === new Date().toDateString();
    return Object.assign(QP.el('time', '', today ? hours.format(date) : dates.format(date)), { dateTime: value, title: dates.format(date) });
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
      listener.textContent = current.listenerPort ? 'QuicNet escucha en el puerto UDP ' + current.listenerPort + ' de este dispositivo.' : '';
      leases.replaceChildren();
      for (const lease of current.leases) {
        const protocol = Object.values(protocols).find(name => lease.protocol.startsWith(name)) ?? lease.protocol;
        const copy = QP.el('span', 'set-copy');
        const expiry = QP.el('small', '', lease.expiresAt ? protocol + ' · se renueva antes de las ' : protocol + ' · sin caducidad');
        if (lease.expiresAt) expiry.append(time(lease.expiresAt));
        copy.append(QP.el('strong', '', lease.purpose === 'listener' ? 'Entrada de contactos' : 'Conexión con un contacto'), expiry);
        const route = QP.el('dl', 'port-route');
        for (const [label, value] of [['Desde Internet', (lease.externalAddress ? lease.externalAddress + ':' : 'Puerto ') + lease.externalPort], ['En este dispositivo', 'UDP ' + lease.internalPort]]) {
          const end = QP.el('div');
          end.append(QP.el('dt', '', label), QP.el('dd', '', value));
          route.append(end);
        }
        const row = QP.el('li');
        row.append(copy, route);
        leases.append(row);
      }
      leases.hidden = current.leases.length === 0;
      empty.hidden = !leases.hidden;
      empty.textContent = current.state === 'unavailable'
        ? 'Ningún puerto abierto. QuicNet puede conectar por otras rutas, aunque algunos contactos tardarán más o necesitarán Tor.'
        : 'Ningún puerto abierto.';
      for (const [key, target] of Object.entries(attempts)) {
        const attempt = current.attempts.find(item => item.protocol.startsWith(protocols[key]));
        if (attempt) {
          const [text, tone] = outcomes[attempt.outcome] ?? ['Resultado desconocido', 'inactive'];
          const result = QP.el('span', 'connection-status', text);
          result.dataset.state = tone;
          target.replaceChildren(result, time(attempt.timestamp));
          const why = attempt.outcome === 'mapped' ? '' : reason(attempt.detail);
          if (why) target.append(QP.el('small', '', why));
        } else {
          target.textContent = current.mode === 'automatic' || current.mode === key ? 'Sin probar todavía' : 'No se usa';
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
