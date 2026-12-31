(() => {
  const byId = id => document.getElementById(id);
  const actions = () => QP.el('div', 'vpn-zone-actions');
  const button = (label, kind, onClick, className = '') => {
    const element = QP.button(label, kind, onClick);
    element.type = 'button';
    if (className) element.classList.add(className);
    return element;
  };
  const labels = {active: 'Activa', paused: 'Pausada', waiting: 'En espera', saved: 'Guardada', expired: 'Caducada', revoked: 'Acceso retirado', error: 'Incidencia'};
  const profiles = [{name: 'Juegos', hint: 'Con descubrimiento en la red', example: '10.0.0.0/24'},
    {name: 'Servicios', hint: 'Conexión directa por IP', example: '192.168.20.0/24'}];
  let workspace, selectedId, requestId = 0, dialogId = 0, writes = 0;
  const mtuStatus = new Map();

  document.addEventListener('DOMContentLoaded', () => {
    if (!byId('vpnZones')) return;
    byId('vpnCreateZone').addEventListener('click', createZone);
    byId('vpnJoinZone').addEventListener('click', joinZone);
    byId('restartAdminBtn').addEventListener('click', restartAsAdmin);
    QP.on('view_changed', ({page}) => { if (page === 'vpn') refresh(); });
    if (QP.state?.page === 'vpn' || location.pathname === '/vpn.html') refresh();
    setInterval(() => {
      if (workspace && !document.hidden && !byId('view-vpn').classList.contains('hidden') && !document.querySelector('dialog[open]')) refresh();
    }, 3000);
  });

  async function refresh() {
    if (writes || (QP.capabilities || window.__qp_capabilities)?.capabilities?.vpn?.available === false) return;
    const pending = ++requestId;
    try {
      const result = await QP.api('/api/vpn/zones');
      if (pending === requestId && Array.isArray(result?.zones) && JSON.stringify(result) !== JSON.stringify(workspace)) {
        const active = document.activeElement;
        if (workspace && active?.matches('#vpnZones button:focus-visible, #vpnZones summary:focus-visible')) return;
        workspace = result;
        render();
      }
    } catch (error) {
      if (pending === requestId && workspace) byId('vpnZonesStatus').textContent = error.message;
    }
  }

  async function change(action, values) {
    ++requestId;
    writes++;
    try {
      const result = await QP.api('/api/vpn/zones', {method: 'POST', headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({action, ...values})});
      if (!result?.success) throw new Error(result?.error || 'No se pudo guardar el cambio.');
      workspace = result.workspace;
      return result;
    } finally { writes--; }
  }

  async function restartAsAdmin(event) {
    const target = event.currentTarget, label = target.textContent;
    target.disabled = true;
    target.textContent = 'Solicitando elevación...';
    try {
      await QP.api('/api/restart-as-admin', {method: 'POST'});
      target.textContent = 'Reiniciando...';
      setTimeout(() => window.location.reload(), 2500);
    } catch {
      target.disabled = false;
      target.textContent = label;
      byId('vpnZonesStatus').textContent = 'No se pudo elevar los permisos.';
    }
  }

  function render(focus = false) {
    byId('vpnZonesStatus').textContent = workspace.error || '';
    byId('vpnAdminNotice').classList.toggle('hidden', !workspace.requiresAdmin);
    const selected = workspace.zones.find(item => item.zone.id === selectedId);
    byId('vpnZones').classList.toggle('is-detail', !!selected);
    byId('vpnZoneOverview').classList.toggle('hidden', !!selected);
    const detail = byId('vpnZoneDetail');
    detail.classList.toggle('hidden', !selected);
    if (selected) {
      renderDetail(detail, selected);
      if (focus) detail.querySelector('h2').focus();
    } else {
      const list = byId('vpnZoneList');
      if (workspace.zones.length) list.replaceChildren(...workspace.zones.map(renderCard));
      else {
        const empty = QP.el('div', 'empty-page');
        empty.innerHTML = '<svg class="icon ui-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#nav-icon-vpn"/></svg>';
        empty.append(QP.el('h2', '', 'Aún no tienes zonas'), QP.el('p', '', 'Una zona une tus equipos como si estuvieran en la misma red local. Crea la primera o pega una invitación.'));
        list.replaceChildren(empty);
      }
      if (focus) (list.querySelector('button') || byId('vpnCreateZone')).focus();
    }
  }

  function badge(state) {
    return QP.el('span', 'badge vpn-zone-state' + (state === 'active' ? ' ok' : state === 'error' || state === 'expired' ? ' warn' : ''), labels[state] || labels.saved);
  }

  function glyph(kind) {
    const icon = QP.el('span', `vpn-zone-glyph ${kind === 1 ? 'services' : 'games'}`);
    icon.setAttribute('aria-hidden', 'true');
    icon.innerHTML = kind === 1
      ? '<svg viewBox="0 0 24 24"><rect x="4" y="4" width="16" height="7" rx="2"/><rect x="4" y="13" width="16" height="7" rx="2"/><path d="M8 7.5h.01M8 16.5h.01M13 7.5h3M13 16.5h3"/></svg>'
      : '<svg viewBox="0 0 24 24"><path d="M7 8h10c2 0 3.2 1.1 3.6 3.3l.7 3.6c.5 2.5-2 3.7-3.5 2l-2.1-2.3H8.3l-2.1 2.3c-1.5 1.7-4 .5-3.5-2l.7-3.6C3.8 9.1 5 8 7 8Zm.5 2v4m-2-2h4m6.5-.7h.01m2 2h.01"/></svg>';
    return icon;
  }

  function renderCard(item) {
    const {zone, localIdentity, state} = item;
    const local = zone.members.find(member => member.identity === localIdentity);
    const card = QP.el('article', 'vpn-zone-card');
    const head = QP.el('div', 'vpn-zone-card-head');
    const title = QP.el('div');
    title.append(QP.el('h3', '', zone.name), QP.el('small', 'mono vpn-zone-subnet', zone.subnet));
    head.append(glyph(zone.kind), title, badge(state));
    const facts = QP.el('dl', 'vpn-zone-facts');
    for (const [label, value, monospace] of [['IP de este equipo', local?.address || '—', true], ['Dispositivos', String(zone.members.length), false]]) {
      const group = QP.el('div');
      group.append(QP.el('dt', '', label), QP.el('dd', monospace ? 'mono' : '', value));
      facts.append(group);
    }
    const open = button('Abrir', 'sm', () => { selectedId = zone.id; render(true); }, 'vpn-zone-open');
    open.setAttribute('aria-label', `Abrir zona ${zone.name}`);
    const footer = QP.el('div', 'vpn-zone-card-footer');
    footer.append(facts, open);
    card.append(head, footer);
    return card;
  }

  function renderDetail(detail, item) {
    const {zone, localIdentity, owned, state, enabled, mtu, error, connectedPeers = 0, connectedMembers = []} = item;
    const local = zone.members.find(member => member.identity === localIdentity);
    const back = button('Mis zonas', 'ghost', () => { selectedId = null; render(true); }, 'vpn-zone-back');
    back.insertAdjacentHTML('afterbegin', '<svg class="icon ui-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#ui-icon-back"/></svg>');
    const head = QP.el('div', 'vpn-zone-detail-head');
    const title = QP.el('div');
    const heading = QP.el('h2', '', zone.name);
    heading.tabIndex = -1;
    title.append(heading, QP.el('p', '', `${profiles[zone.kind].name} · ${zone.subnet}`));
    const controls = actions();
    const pause = button(enabled ? 'Pausar zona' : 'Reanudar zona', '', async event => {
      const target = event.currentTarget;
      target.disabled = true;
      try { await change('preferences', {id: zone.id, revision: zone.revision, enabled: !enabled, mtu}); render(true); }
      catch (failure) { byId('vpnZonesStatus').textContent = failure.message; target.disabled = false; }
    });
    controls.append(pause);
    head.append(title, badge(state));
    const ip = QP.el('div', 'vpn-zone-detail-ip');
    if (local) ip.append(QP.el('span', '', 'Tu IP'), copyButton(local.address));
    if (local && !owned && zone.allowAddressRequests)
      ip.append(button('Solicitar otra IP', 'ghost', () => requestAddress(item, local)));
    if (error) ip.append(QP.el('span', 'vpn-zone-status', error));
    ip.append(controls);
    const devices = QP.el('section', 'vpn-zone-devices');
    const deviceHead = QP.el('div', 'vpn-zone-device-head');
    deviceHead.append(QP.el('h3', '', 'Dispositivos'));
    if (owned) deviceHead.append(button('Invitar', 'primary', () => invite(item)));
    devices.append(deviceHead);
    for (const member of zone.members) {
      const row = QP.el('div', 'vpn-zone-device');
      const name = QP.el('div');
      const isLocal = member.identity === localIdentity;
      const connected = connectedMembers.includes(member.identity);
      const status = isLocal ? 'Este equipo' : `${connected ? 'Conectado' : 'Sin conexión'} · ${member.reserved ? 'IP reservada' : 'IP automática'}`;
      name.append(QP.el('strong', '', member.name), QP.el('small', connected ? 'vpn-zone-connected' : '', status));
      const deviceActions = actions();
      deviceActions.append(copyButton(member.address));
      if (owned) deviceActions.append(button('Editar IP', 'ghost', () => editMember(item, member)));
      if (owned && !isLocal) {
        const remove = button('Quitar', 'ghost', () => removeMember(item, member));
        remove.setAttribute('aria-label', `Quitar a ${member.name}`);
        deviceActions.append(remove);
      }
      row.append(name, deviceActions);
      devices.append(row);
    }
    const advanced = QP.el('details', 'disclosure vpn-zone-advanced');
    advanced.open = detail.dataset.zone === zone.id && (detail.querySelector('details')?.open ?? false);
    detail.dataset.zone = zone.id;
    const measurement = mtuStatus.get(zone.id);
    // One row per setting: what it is and its current value on the left, the way to change it on the right.
    const options = QP.el('div', 'vpn-zone-options');
    const option = (title, value, control) => {
      const row = QP.el('div', 'vpn-zone-option');
      const copy = QP.el('div');
      copy.append(QP.el('strong', '', title), QP.el('p', '', value));
      row.append(copy, control);
      options.append(row);
    };
    const mtuPanel = QP.el('div', 'vpn-zone-option');
    const mtuLabel = QP.el('div');
    mtuLabel.append(QP.el('strong', '', 'Tamaño máximo de paquete (MTU)'), QP.el('p', 'mono vpn-zone-mtu-current', `${mtu} bytes`));
    const find = button(measurement?.busy ? 'Midiendo…' : 'Buscar MTU óptimo', '', () => optimizeMtu(item));
    find.id = 'vpnZoneMtuButton';
    find.disabled = state !== 'active' || !connectedPeers || !!measurement?.busy;
    find.setAttribute('aria-describedby', 'vpnZoneMtuStatus');
    const status = QP.el('p', measurement?.error ? 'vpn-zone-mtu-result error' : 'vpn-zone-mtu-result', measurement?.message ||
      (connectedPeers ? 'Mide los dispositivos conectados y aplica el mayor tamaño compatible con todos.' : 'Conecta al menos un dispositivo de esta zona para medir.'));
    status.id = 'vpnZoneMtuStatus';
    status.setAttribute('role', 'status');
    mtuLabel.append(status);
    mtuPanel.append(mtuLabel, find);
    advanced.append(QP.el('summary', '', 'Ajustes avanzados'), options);
    if (owned) {
      const preference = button(zone.allowAddressRequests ? 'Desactivar solicitudes de IP' : 'Permitir solicitudes de IP', '', async event => {
        const target = event.currentTarget;
        target.disabled = true;
        try { await change('allow-address-requests', {id: zone.id, revision: zone.revision, enabled: !zone.allowAddressRequests}); render(true); }
        catch (failure) { byId('vpnZonesStatus').textContent = failure.message; target.disabled = false; }
      });
      option('Nombre', zone.name, button('Cambiar nombre', '', () => {
        const name = input('Nombre de la zona', 'input', {required: true, maxLength: 80, autofocus: true, value: zone.name});
        modal('Cambiar nombre de la zona', 'Guardar nombre', [name.field], async () => {
          await change('rename', {id: zone.id, revision: zone.revision, name: name.control.value.trim()});
          return () => render(true);
        });
      }));
      option('Solicitudes de IP', zone.allowAddressRequests ? 'Los miembros pueden pedirte otra dirección.' : 'Solo tú puedes cambiar direcciones.', preference);
    }
    if (local) {
      const routing = item.routing;
      const gateway = zone.members.find(member => member.identity === routing?.gateway);
      const summary = routing ? (routing.forward ? 'Compartes rutas desde este equipo' : `Salida por ${gateway?.name || 'un dispositivo que ya no pertenece a la zona'}`) : 'Conexión directa dentro de la zona';
      option('Rutas y salida', summary, button('Configurar rutas y salida', '', () => configureRoutes(item)));
    }
    options.append(mtuPanel);
    detail.replaceChildren(back, head, ip, devices);
    if (zone.kind === 0 && connectedPeers)
      detail.append(QP.el('p', 'vpn-zone-game-help', 'Si la partida no aparece, usa la IP del anfitrión.'));
    detail.append(advanced);
  }

  function configureRoutes({zone, localIdentity, routing}) {
    const mode = input('Modo de salida', 'select', {autofocus: true});
    for (const [value, label] of [['direct', 'Solo esta zona'], ['use', 'Usar otro dispositivo como salida'], ['offer', 'Compartir rutas desde este equipo']]) {
      const option = QP.el('option', '', label);
      option.value = value;
      mode.control.append(option);
    }
    mode.control.value = routing?.forward ? 'offer' : routing ? 'use' : 'direct';
    const peer = input('Dispositivo de salida', 'select');
    for (const member of zone.members.filter(member => member.identity !== localIdentity)) {
      const option = QP.el('option', '', member.name);
      option.value = member.identity;
      peer.control.append(option);
    }
    if (routing?.gateway) peer.control.value = routing.gateway;
    const prefixes = input('Destinos IPv4 (CIDR)', 'textarea', {value: routing?.routes.join('\n') || '',
      placeholder: '192.168.50.0/24', maxLength: 4096, spellcheck: false});
    const hint = QP.el('p', 'muted', 'Usa 0.0.0.0/0 para todo el tráfico IPv4 externo. La salida debe estar configurada para compartir esos destinos y tener ruta de retorno o NAT.');
    function updateFields() {
      const use = mode.control.value === 'use';
      const direct = mode.control.value === 'direct';
      peer.field.classList.toggle('hidden', !use);
      peer.control.required = use;
      prefixes.field.classList.toggle('hidden', direct);
      prefixes.control.required = !direct;
      hint.classList.toggle('hidden', direct);
    }
    mode.control.addEventListener('change', updateFields);
    updateFields();
    modal('Rutas y salida de la zona', 'Guardar rutas', [mode.field, peer.field, prefixes.field, hint], async () => {
      const selection = mode.control.value;
      await change('routing', {id: zone.id, revision: zone.revision, enabled: selection === 'offer',
        identity: selection === 'use' ? peer.control.value : null, routes: selection === 'direct' ? '' : prefixes.control.value.trim()});
      return () => render(true);
    });
  }


  async function optimizeMtu({zone}) {
    if (mtuStatus.get(zone.id)?.busy) return;
    mtuStatus.set(zone.id, {busy: true, message: 'Midiendo los tamaños de paquete con los dispositivos conectados…'});
    render();
    ++requestId;
    writes++;
    try {
      const result = await QP.api('/api/vpn/zones/mtu', {method: 'POST', headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({id: zone.id, revision: zone.revision})});
      workspace = result.workspace;
      const measured = result.measuredPeers === 1 ? '1 dispositivo' : `${result.measuredPeers} dispositivos`;
      mtuStatus.set(zone.id, {message: `Aplicado tras medir ${measured}.`});
    } catch (error) {
      mtuStatus.set(zone.id, {error: true, message: error.message});
    } finally {
      writes--;
      render();
      if (selectedId === zone.id) {
        byId('vpnZoneMtuButton')?.focus({preventScroll: true});
        if (matchMedia('(max-width: 700px)').matches) byId('vpnZoneMtuStatus')?.scrollIntoView({block: 'end'});
      }
    }
  }

  function copyButton(value) {
    const copy = button(value, '', async () => {
      try { await navigator.clipboard.writeText(value); QP.toast('Copiado al portapapeles'); }
      catch { QP.toast('No se pudo copiar al portapapeles.', 'error'); }
    });
    copy.classList.add('mono');
    copy.setAttribute('aria-label', `Copiar IP ${value}`);
    return copy;
  }

  function input(label, type, options = {}) {
    const field = QP.el('label', 'field');
    const control = QP.el(type, 'input');
    Object.assign(control, options);
    field.append(QP.el('span', '', label), control);
    return {field, control};
  }

  function modal(title, label, fields, submit) {
    const opener = document.activeElement;
    const dialog = QP.el('dialog', 'confirmation-dialog vpn-zone-dialog');
    const heading = QP.el('h2', '', title);
    heading.id = `vpnZoneDialogTitle${++dialogId}`;
    dialog.setAttribute('aria-labelledby', heading.id);
    const form = QP.el('form');
    const error = QP.el('p', 'vpn-zone-form-error');
    error.setAttribute('role', 'alert');
    const buttons = QP.el('div', 'dialog-actions');
    const cancel = button('Cancelar', '', () => dialog.close());
    const save = QP.el('button', 'btn primary', label);
    save.type = 'submit';
    buttons.append(cancel, save);
    form.append(heading, ...fields, error, buttons);
    let afterClose;
    form.addEventListener('submit', async event => {
      event.preventDefault();
      if (save.disabled) return;
      save.disabled = true;
      cancel.disabled = true;
      error.textContent = '';
      try {
        afterClose = await submit();
        dialog.close();
      } catch (failure) { error.textContent = failure.message; save.disabled = false; cancel.disabled = false; }
    });
    dialog.addEventListener('close', () => {
      dialog.remove();
      if (opener?.isConnected && document.activeElement === document.body) opener.focus({preventScroll: true});
      afterClose?.();
    }, {once: true});
    dialog.addEventListener('cancel', event => { if (save.disabled) event.preventDefault(); });
    document.body.append(dialog);
    dialog.append(form);
    dialog.showModal();
  }

  function createZone() {
    const name = input('Nombre de la zona', 'input', {required: true, maxLength: 80, placeholder: 'Por ejemplo, Juegos con amigos', autofocus: true});
    const subnet = input('Subred IPv4', 'input', {required: true, spellcheck: false, value: workspace.suggestions?.[0] || profiles[0].example});
    const local = input('Reservar IP de este equipo', 'input', {spellcheck: false, placeholder: 'Asignación automática'});
    const advanced = QP.el('details', 'disclosure vpn-zone-create-advanced');
    advanced.append(QP.el('summary', '', 'Reservar una IP (opcional)'), local.field);
    const kind = QP.el('fieldset', 'vpn-zone-profiles');
    kind.append(QP.el('legend', '', 'Tipo de zona'));
    let profile = 0;
    let suggested = subnet.control.value;
    profiles.forEach(({name: title, hint, example}, index) => {
      const option = QP.el('label', 'vpn-zone-profile');
      const radio = QP.el('input');
      Object.assign(radio, {type: 'radio', name: 'zoneProfile', checked: index === 0});
      radio.addEventListener('change', () => {
        profile = index;
        const next = workspace.suggestions?.[index] || example;
        if (subnet.control.value === suggested) subnet.control.value = next;
        suggested = next;
      });
      const words = QP.el('span', '', title);
      words.append(QP.el('small', '', hint));
      option.append(radio, words);
      kind.append(option);
    });
    modal('Crear una zona', 'Crear zona', [name.field, kind, subnet.field, advanced], async () => {
      const result = await change('create', {name: name.control.value.trim(), kind: profile, subnet: subnet.control.value.trim(), address: local.control.value.trim()});
      selectedId = result.id;
      return () => render(true);
    });
  }

  function joinZone() {
    const code = input('Código de invitación', 'textarea', {required: true, autofocus: true, spellcheck: false, maxLength: 125000});
    modal('Unirme a una zona', 'Revisar invitación', [code.field], async () => {
      const value = code.control.value.trim();
      const preview = await QP.api('/api/vpn/zones/invitation', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({code: value})});
      return () => {
        const owner = QP.el('p', 'muted vpn-zone-invitation-owner');
        owner.append(QP.el('span', '', `Propietario: ${preview.owner}`), QP.el('code', 'mono', preview.ownerIdentity));
        const network = QP.el('p', '', `${preview.subnet} · Tu IP ${preview.address}`);
        modal(`Unirme a ${preview.name}`, 'Aceptar invitación', [owner, network], async () => {
          const result = await change('join', {code: value});
          selectedId = result.id;
          return () => render(true);
        });
      };
    });
  }

  function invite(item) {
    const {zone} = item;
    const contact = input('Dispositivo', 'select', {required: true, autofocus: true});
    for (const entry of workspace.contacts || []) {
      if (entry.identity === item.localIdentity) continue;
      const option = QP.el('option', '', entry.name);
      option.value = entry.identity;
      contact.control.append(option);
    }
    if (!contact.control.options.length) { QP.toast('Guarda primero un contacto para poder invitarlo.', 'warn'); return; }
    const address = input('Reservar IP (opcional)', 'input', {spellcheck: false, placeholder: 'Asignación automática'});
    modal(`Invitar a ${zone.name}`, 'Generar invitación', [contact.field, address.field], async () => {
      const result = await change('invite', {id: zone.id, revision: zone.revision, identity: contact.control.value, address: address.control.value.trim()});
      const name = contact.control.selectedOptions[0].textContent;
      return () => { render(); showInvitation(result.code, result.delivering ? name : ''); };
    });
  }

  function showInvitation(value, delivering) {
    const sent = delivering ? [QP.el('p', '', `Se la hemos enviado a ${delivering}. Entrará sola o tendrá que aceptarla, según sus permisos. Te avisaremos de la respuesta.`)] : [];
    const code = input(delivering ? 'Código, por si no le llega' : 'Código para compartir con el dispositivo invitado', 'textarea', {readOnly: true, value});
    modal(delivering ? 'Invitación enviada' : 'Invitación preparada', 'Copiar invitación', [...sent, code.field], async () => {
      try { await navigator.clipboard.writeText(value); }
      catch { code.control.select(); throw new Error('Selecciona el código y cópialo manualmente.'); }
      return () => QP.toast('Invitación copiada');
    });
  }

  function editMember(item, member) {
    const {zone} = item;
    const address = input(`IP de ${member.name}`, 'input', {required: true, autofocus: true, spellcheck: false, value: member.address});
    modal('Reservar una IP', 'Guardar IP', [address.field], async () => {
      await change('reserve', {id: zone.id, revision: zone.revision, identity: member.identity, address: address.control.value.trim()});
      return () => render(true);
    });
  }

  function requestAddress({zone}, member) {
    const address = input('IP que quieres reservar', 'input', {required: true, autofocus: true, spellcheck: false, value: member.address});
    const hint = QP.el('p', 'muted', 'El propietario debe estar conectado y la dirección debe estar libre.');
    modal('Solicitar otra IP', 'Solicitar IP', [hint, address.field], async () => {
      await change('request-address', {id: zone.id, revision: zone.revision, address: address.control.value.trim()});
      return () => { render(true); QP.toast('IP reservada'); };
    });
  }

  async function removeMember(item, member) {
    const {zone} = item;
    const confirmed = await QP.confirmAction({title: `Quitar a ${member.name}`, message: `El dispositivo perderá el acceso a ${zone.name}.`, confirmLabel: 'Quitar dispositivo', danger: true});
    if (!confirmed) return;
    try { await change('remove', {id: zone.id, revision: zone.revision, identity: member.identity}); render(true); }
    catch (error) { byId('vpnZonesStatus').textContent = error.message; }
  }
})();
