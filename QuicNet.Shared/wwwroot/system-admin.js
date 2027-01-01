// Estado, servicios y energía del equipo de un contacto. Ese equipo decide en cada petición; aquí solo se enseña lo que
// contesta y se ofrece lo que dice saber hacer. API: /api/system-admin.
(() => {
  const STATES = {active: 'En marcha', failed: 'Con fallo', inactive: 'Parado', activating: 'Arrancando', deactivating: 'Parando', reloading: 'Recargando'};
  const el = (tag, className, text) => QP.el(tag, className, text);
  const short = name => name.replace(/\.service$/, '');

  // Sin pasar por QP.api: un contacto sin conexión o sin permiso no es un error que haya que registrar.
  async function ask(peerId, operation, target, count) {
    const response = await fetch('/api/system-admin', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({peerId, operation, target, count})});
    let data = {};
    try { data = await response.json(); } catch { }
    if (!response.ok || data.success === false) throw new Error(data.error || data.message || 'No se pudo completar la solicitud.');
    return data.supported ? data.reply : {result: 'unsupported', message: 'La versión de QuicNet de ese equipo todavía no tiene administración.'};
  }

  const uptime = seconds => seconds >= 172800 ? `${Math.floor(seconds / 86400)} días` : QP.formatDuration(seconds);

  function usage(label, used, total, detail) {
    const percent = total > 0 ? Math.min(100, Math.round(used / total * 100)) : 0;
    const row = el('div', 'system-usage'), meter = el('div', 'meter'), fill = el('span');
    row.dataset.level = percent >= 90 ? 'high' : 'normal';
    fill.style.width = percent + '%';
    meter.setAttribute('role', 'meter');
    meter.setAttribute('aria-label', label);
    meter.setAttribute('aria-valuemin', '0');
    meter.setAttribute('aria-valuemax', '100');
    meter.setAttribute('aria-valuenow', String(percent));
    meter.append(fill);
    row.append(el('strong', '', label), el('span', '', detail), meter);
    return row;
  }

  function open(peer) {
    const name = peer.name || 'Este contacto';
    return QP.adminGuard.dialog((show, close) => {
      const title = el('h2', '', `Equipo de ${name}`), lead = el('p', 'admin-lead', 'Preguntando…');
      lead.setAttribute('role', 'status');
      const overview = el('div', 'system-overview'), services = el('section', 'system-services'), problem = el('p', 'admin-error');
      problem.setAttribute('role', 'alert');
      const foot = el('div', 'dialog-actions'), done = QP.button('Cerrar', '', () => close(null));
      foot.append(done);
      title.tabIndex = -1;
      title.dataset.autofocus = '';
      show(title, lead, problem, overview, services, foot);

      let access, list = [], opened = '', query = '';
      const can = operation => access.manage !== 'deny' && access.operations.includes(operation);
      const may = (service, operation) => can(operation) && (access.services.includes('*') || access.services.includes(service));

      /** Una petición, con el código por medio si ese equipo lo pide. Nulo si no ha salido bien. */
      async function run(operation, target, count) {
        problem.textContent = '';
        try {
          let reply = await ask(peer.id, operation, target, count);
          if (reply.result === 'code') {
            if (!await QP.adminGuard.unlock(peer.id)) return null;
            reply = await ask(peer.id, operation, target, count);
          }
          if (reply.result === 'ok') return reply;
          problem.textContent = reply.message || (reply.result === 'denied' ? 'Ese equipo no te lo permite.'
            : reply.result === 'code' ? 'Ese equipo sigue pidiendo el código.' : 'No se ha podido completar.');
        } catch (failure) { problem.textContent = failure.message; }
        return null;
      }

      const change = (label, operation, target, question, danger) => {
        const button = QP.button(label, danger ? 'danger' : '', async () => {
          if (question && !await QP.confirmAction({...question, danger: true})) return;
          const row = button.parentElement;
          for (const item of row.querySelectorAll('button')) item.disabled = true;
          button.textContent = 'Espera…';
          const reply = await run(operation, target);
          button.textContent = label;
          for (const item of row.querySelectorAll('button')) item.disabled = false;
          if (!reply) return;
          if (target) await loadServices();
          else lead.textContent = operation === 'power.off' ? 'El equipo se está apagando.' : 'El equipo se está reiniciando. Volverá a conectarse solo.';
        });
        button.type = 'button';
        return button;
      };

      async function fillDetail(detail, service) {
        const buttons = el('div', 'system-service-actions'), stops = {title: `¿Parar ${short(service.name)}?`, confirmLabel: 'Parar',
          message: `Lo que dependa de ${short(service.name)} dejará de funcionar en ese equipo hasta que lo inicies.`};
        const running = ['active', 'activating', 'reloading'].includes(service.active);
        if (running && may(service.name, 'service.restart')) buttons.append(change('Reiniciar', 'service.restart', service.name));
        if (running && may(service.name, 'service.stop')) buttons.append(change('Parar', 'service.stop', service.name, stops, true));
        if (!running && may(service.name, 'service.start')) buttons.append(change('Iniciar', 'service.start', service.name));
        const log = el('pre', 'system-log', 'Leyendo el registro…');
        log.tabIndex = 0;
        log.setAttribute('aria-label', 'Registro de ' + short(service.name));
        detail.replaceChildren(...(buttons.childElementCount ? [buttons] : []), log);
        const reply = await run('logs', service.name, 100);
        log.textContent = reply ? reply.lines?.join('\n') || 'Sin entradas en el registro.' : 'No se ha podido leer el registro.';
        log.scrollTop = log.scrollHeight;
      }

      const rows = el('div', 'system-service-list'), empty = el('p', 'muted', 'Ningún servicio coincide.');
      function paintServices() {
        const words = query.toLowerCase().trim();
        const found = list.filter(item => words ? (item.name + ' ' + item.description).toLowerCase().includes(words)
          : item.active !== 'inactive' || item.name === opened);
        empty.hidden = found.length > 0;
        rows.replaceChildren(...found.map(service => {
          const row = el('div', 'system-service'), head = el('button', 'system-service-head'), copy = el('span', 'system-service-copy');
          head.type = 'button';
          head.dataset.service = service.name;
          const state = el('span', 'system-state', STATES[service.active] || service.active);
          state.dataset.state = service.active;
          copy.append(el('strong', '', short(service.name)), el('span', '', service.description));
          head.append(copy, state);
          const detail = el('div', 'system-service-detail');
          const expand = on => {
            head.setAttribute('aria-expanded', String(on));
            detail.hidden = !on;
            if (on) void fillDetail(detail, service);
          };
          head.addEventListener('click', () => {
            const on = opened !== service.name;
            const before = rows.querySelector('[aria-expanded=true]');
            if (before && before !== head) { before.setAttribute('aria-expanded', 'false'); before.nextElementSibling.hidden = true; }
            opened = on ? service.name : '';
            expand(on);
          });
          expand(opened === service.name);
          row.append(head, detail);
          return row;
        }));
      }

      async function loadServices() {
        const reply = await run('services');
        if (!reply) return;
        const rank = item => item.active === 'failed' ? 0 : 1;
        list = (reply.services || []).sort((a, b) => rank(a) - rank(b) || a.name.localeCompare(b.name));
        if (!services.childElementCount) {
          const field = el('label', 'system-search'), input = el('input', 'input');
          input.type = 'search';
          input.placeholder = 'Buscar también entre los parados';
          input.setAttribute('aria-label', 'Buscar un servicio');
          input.addEventListener('input', () => { query = input.value; paintServices(); });
          field.append(input);
          services.append(el('h3', '', 'Servicios'), field, rows, empty);
        }
        const focused = document.activeElement?.dataset?.service || (rows.contains(document.activeElement) ? opened : '');
        paintServices();
        if (focused) rows.querySelector(`[data-service="${CSS.escape(focused)}"]`)?.focus({preventScroll: true});
      }

      function paintStatus(status) {
        lead.textContent = `${status.host} · ${status.system} · encendido hace ${uptime(status.uptimeSeconds)}`;
        const used = status.memoryTotal - status.memoryAvailable, free = (bytes, total) => `${QP.fmtBytes(bytes)} libres de ${QP.fmtBytes(total)}`;
        overview.replaceChildren();
        if (status.memoryAvailable > 0) overview.append(usage('Memoria', used, status.memoryTotal, free(status.memoryAvailable, status.memoryTotal)));
        for (const disk of status.disks) overview.append(usage('Disco ' + disk.mount, disk.total - disk.free, disk.total, free(disk.free, disk.total)));
        if (status.load?.length) overview.append(usage('Carga', status.load[0], status.processors, `${status.load[0].toLocaleString('es')} con ${status.processors} procesadores`));
        const notes = [...(status.restartNeeded ? ['Tiene actualizaciones que esperan un reinicio.'] : []), ...status.problems];
        if (notes.length) {
          const box = el('ul', 'system-notes');
          box.append(...notes.map(text => el('li', '', text)));
          overview.append(box);
        }
      }

      void (async () => {
        const first = await run('access');
        if (!first) { lead.textContent = ''; return; }
        access = first.access;
        if (access.view === 'deny' && access.manage === 'deny') {
          lead.textContent = `${name} no te ha dado permiso para ver ni administrar su equipo. Puede dártelo en los permisos de tu contacto.`;
          return;
        }
        if (access.view === 'deny') lead.textContent = `${name} no te deja ver el estado de su equipo.`;
        else {
          const reply = await run('status');
          if (!reply) { lead.textContent = ''; return; }
          paintStatus(reply.status);
          if (access.operations.includes('services')) await loadServices();
        }
        const power = [];
        if (can('power.reboot')) power.push(change('Reiniciar equipo', 'power.reboot', undefined, {title: `¿Reiniciar el equipo de ${name}?`,
          confirmLabel: 'Reiniciar', message: 'Se cerrará todo lo que esté abierto. Volverá a conectarse cuando arranque.'}));
        if (can('power.off')) power.push(change('Apagar equipo', 'power.off', undefined, {title: `¿Apagar el equipo de ${name}?`,
          confirmLabel: 'Apagar', message: 'No podrás volver a encenderlo desde aquí.'}, true));
        foot.prepend(...power);
      })();
    }, {className: 'system-admin'});
  }

  QP.systemAdmin = {open};
})();
