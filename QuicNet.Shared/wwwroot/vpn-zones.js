// La pantalla de redes privadas: la lista de zonas, el detalle de una y los diálogos que la cambian.
(() => {
  const byId = id => document.getElementById(id);
  const {button, actions, icon, copyButton, copyText, download, input, select, toggle, switchRow, section, modal, bits, speed, networks, accessName, ago,
    limitInput, accessInput, trafficChart} = window.QuicNetVpnKit;
  const el = (...args) => QP.el(...args);
  const labels = {active: 'Activa', paused: 'Apagada', waiting: 'En espera', saved: 'Guardada', expired: 'Caducada', revoked: 'Acceso retirado', error: 'Incidencia'};
  const profiles = [{name: 'Juegos', hint: 'Con descubrimiento en la red', example: '10.0.0.0/24'},
    {name: 'Servicios', hint: 'Conexión directa por IP', example: '192.168.20.0/24'}];
  const everything = '0.0.0.0/0';
  let workspace, stats = new Map(), selectedId, tab = 'devices', requestId = 0, writes = 0, editing = false;
  let live = []; // Lo que se actualiza con cada medición sin volver a dibujar nada.

  document.addEventListener('DOMContentLoaded', () => {
    if (!byId('vpnZones')) return;
    byId('vpnCreateZone').addEventListener('click', createZone);
    byId('vpnJoinZone').addEventListener('click', joinZone);
    byId('vpnImportZone').addEventListener('click', importFile);
    byId('restartAdminBtn').addEventListener('click', restartAsAdmin);
    QP.on('view_changed', ({page}) => { if (page === 'vpn') refresh(); });
    if (QP.state?.page === 'vpn' || location.pathname === '/vpn.html') refresh();
    const visible = () => workspace && !document.hidden && !byId('view-vpn').classList.contains('hidden');
    setInterval(() => { if (visible() && !document.querySelector('dialog[open]')) refresh(); }, 3000);
    setInterval(() => { if (visible()) refreshStats(); }, 1000);
  });

  // ---- Datos ----
  async function refresh() {
    if (writes || (QP.capabilities || window.__qp_capabilities)?.capabilities?.vpn?.available === false) return;
    const pending = ++requestId;
    try {
      const result = await QP.api('/api/vpn/zones');
      if (pending === requestId && Array.isArray(result?.zones) && JSON.stringify(result) !== JSON.stringify(workspace)) {
        const active = document.activeElement;
        if (workspace && (editing || active?.matches('#vpnZones :is(button, summary, input, [tabindex]):focus-visible'))) return;
        const first = !workspace;
        workspace = result;
        if (first) await refreshStats();
        render();
      }
    } catch (error) {
      if (pending === requestId && workspace) status(error.message);
    }
  }

  let measuring = false;
  async function refreshStats() {
    if (measuring) return;
    measuring = true;
    try {
      const result = await QP.api('/api/vpn/zones/stats');
      stats = new Map((result?.zones || []).map(zone => [zone.id, zone]));
      for (const update of live) update();
    } catch { /* Las cifras anteriores siguen en pantalla y se vuelve a pedir en un segundo. */ }
    finally { measuring = false; }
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

  const find = id => workspace.zones.find(item => item.zone.id === id);
  const on = (item, action, values = {}) => change(action, {id: item.zone.id, revision: find(item.zone.id)?.zone.revision ?? item.zone.revision, ...values});
  const saveSettings = (item, settings, mtu = 0) => on(item, 'settings', {settings, mtu});
  const peerSettings = (item, identity) => item.settings?.peers?.find(peer => peer.identity === identity) || {identity, routes: [], from: [], uploadLimit: 0, downloadLimit: 0};
  const peerStats = (id, identity) => stats.get(id)?.peers.find(peer => peer.identity === identity);
  const reachable = item => item.zone.members.filter(member => member.identity !== item.localIdentity && (!item.zone.isolated || item.owned || member.identity === item.zone.owner));
  const readConfig = query => QP.api(`/api/vpn/zones/config?${new URLSearchParams(query)}`);
  const status = text => { byId('vpnZonesStatus').textContent = text || ''; };
  function watch(update) { live.push(update); update(); }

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
      status('No se pudo elevar los permisos.');
    }
  }

  // ---- Lista ----
  function render(focus = false) {
    live = [];
    status(workspace.error);
    byId('vpnAdminNotice').classList.toggle('hidden', !workspace.requiresAdmin);
    const selected = find(selectedId);
    byId('vpnZones').classList.toggle('is-detail', !!selected);
    byId('vpnZoneOverview').classList.toggle('hidden', !!selected);
    const detail = byId('vpnZoneDetail');
    detail.classList.toggle('hidden', !selected);
    if (selected) {
      renderDetail(detail, selected);
      if (focus) detail.querySelector('h2').focus();
      return;
    }
    renderSummary();
    renderNewFiles();
    const list = byId('vpnZoneList');
    if (workspace.zones.length) {
      const groups = [['Las que alojas', workspace.zones.filter(item => item.owned)], ['A las que te conectas', workspace.zones.filter(item => !item.owned)]];
      list.replaceChildren(...groups.filter(([, items]) => items.length).map(([title, items]) => {
        const group = el('section', 'vpn-zone-group');
        const grid = el('div', 'vpn-zone-list');
        grid.append(...items.map(renderCard));
        group.append(el('h2', '', title), grid);
        return group;
      }));
    } else {
      const empty = el('div', 'empty-page');
      empty.innerHTML = '<svg class="icon ui-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#nav-icon-vpn"/></svg>';
      empty.append(el('h2', '', 'Aún no tienes zonas'), el('p', '', 'Una zona une tus equipos como si estuvieran en la misma red local. Crea la primera, pega una invitación o importa un archivo.'));
      list.replaceChildren(empty);
    }
    if (focus) (list.querySelector('.vpn-zone-open') || byId('vpnCreateZone')).focus();
  }

  function stat(label, read, className = '') {
    const tile = el('div', `vpn-stat ${className}`.trim());
    const value = el('dd'), note = el('small');
    tile.append(el('dt', '', label), value, note);
    watch(() => {
      const [main, extra = ''] = read();
      value.textContent = main;
      note.textContent = extra;
    });
    return tile;
  }

  function renderSummary() {
    const summary = byId('vpnSummary');
    summary.classList.toggle('hidden', !workspace.zones.length);
    if (!workspace.zones.length) return;
    const sum = key => [...stats.values()].reduce((total, zone) => total + zone[key], 0);
    const active = workspace.zones.filter(item => item.state === 'active').length;
    summary.replaceChildren(
      stat('Zonas activas', () => [`${active} de ${workspace.zones.length}`]),
      stat('Equipos conectados', () => [String(new Set([...stats.values()].flatMap(zone => zone.peers.filter(peer => peer.connected).map(peer => peer.identity))).size)]),
      stat('Ahora', () => [`↓ ${speed(sum('receiveRate'))}`, `↑ ${speed(sum('sendRate'))}`]),
      stat('Uso total', () => [QP.fmtBytes(sum('totalSent') + sum('totalReceived')), `↓ ${QP.fmtBytes(sum('totalReceived'))} · ↑ ${QP.fmtBytes(sum('totalSent'))}`]));
  }

  function renderNewFiles() {
    byId('vpnNewFiles').replaceChildren(...(workspace.newFiles || []).map(file => {
      const row = el('div', 'vpn-notice');
      const copy = el('div');
      copy.append(el('strong', 'mono', file), el('span', '', 'Está en la carpeta de configuración y todavía no se usa.'));
      const review = button('Revisar', '', () => guarded(async () => reviewConfig((await readConfig({file})).text, file)));
      review.setAttribute('aria-label', `Revisar ${file}`);
      row.append(icon('chat-icon-document'), copy, review);
      return row;
    }));
  }

  async function guarded(action) {
    try { status(''); await action(); } catch (error) { status(error.message); }
  }

  function badge(state) {
    return el('span', 'badge vpn-zone-state' + (state === 'active' ? ' ok' : state === 'error' || state === 'expired' ? ' warn' : ''), labels[state] || labels.saved);
  }

  function glyph(kind) {
    const shape = el('span', `vpn-zone-glyph ${kind === 1 ? 'services' : 'games'}`);
    shape.setAttribute('aria-hidden', 'true');
    shape.innerHTML = kind === 1
      ? '<svg viewBox="0 0 24 24"><rect x="4" y="4" width="16" height="7" rx="2"/><rect x="4" y="13" width="16" height="7" rx="2"/><path d="M8 7.5h.01M8 16.5h.01M13 7.5h3M13 16.5h3"/></svg>'
      : '<svg viewBox="0 0 24 24"><path d="M7 8h10c2 0 3.2 1.1 3.6 3.3l.7 3.6c.5 2.5-2 3.7-3.5 2l-2.1-2.3H8.3l-2.1 2.3c-1.5 1.7-4 .5-3.5-2l.7-3.6C3.8 9.1 5 8 7 8Zm.5 2v4m-2-2h4m6.5-.7h.01m2 2h.01"/></svg>';
    return shape;
  }

  const power = (item, visible) => toggle(`Activar ${item.zone.name}`, item.enabled, async enabled => {
    await on(item, 'preferences', {enabled, mtu: item.mtu});
    render();
  }, visible).field;

  function renderCard(item) {
    const {zone, localIdentity, state} = item;
    const local = zone.members.find(member => member.identity === localIdentity);
    const card = el('article', 'vpn-zone-card' + (item.enabled ? '' : ' is-off'));
    const head = el('div', 'vpn-zone-card-head');
    const title = el('div');
    title.append(el('h3', '', zone.name), el('small', 'mono vpn-zone-subnet', zone.subnet));
    head.append(glyph(zone.kind), title, power(item));
    const facts = el('dl', 'vpn-zone-facts');
    const fact = (label, read, className = '') => {
      const group = el('div'), value = el('dd', className);
      group.append(el('dt', '', label), value);
      facts.append(group);
      watch(() => { value.textContent = read(stats.get(zone.id)); });
    };
    fact('IP de este equipo', () => local?.address || '—', 'mono');
    fact('Conectados', zoneStats => `${zoneStats?.connected ?? item.connectedPeers} de ${reachable(item).length}`);
    fact('Ahora', zoneStats => `↓ ${speed(zoneStats?.receiveRate)} ↑ ${speed(zoneStats?.sendRate)}`);
    fact('Uso total', zoneStats => QP.fmtBytes((zoneStats?.totalSent || 0) + (zoneStats?.totalReceived || 0)));
    const open = button('Abrir', 'sm', () => { selectedId = zone.id; tab = 'devices'; render(true); }, 'vpn-zone-open');
    open.setAttribute('aria-label', `Abrir zona ${zone.name}`);
    const footer = el('div', 'vpn-zone-card-footer');
    footer.append(badge(state));
    if (item.fileChanged) footer.append(el('span', 'badge warn', 'Archivo editado'));
    footer.append(open);
    card.append(head, facts);
    if (item.error) card.append(el('p', 'vpn-zone-status', item.error));
    card.append(footer);
    return card;
  }

  // ---- Detalle ----
  function renderDetail(detail, item) {
    const {zone, localIdentity, owned, state, error} = item;
    const local = zone.members.find(member => member.identity === localIdentity);
    editing = false;
    const back = button('Mis zonas', 'ghost', () => { selectedId = null; render(true); }, 'vpn-zone-back');
    back.prepend(icon('ui-icon-back'));
    const head = el('div', 'vpn-zone-detail-head');
    const title = el('div'), heading = el('h2', '', zone.name);
    heading.tabIndex = -1;
    title.append(heading, el('p', '', `${profiles[zone.kind].name} · ${zone.subnet} · ${owned ? 'La alojas tú' : `De ${zone.members.find(member => member.identity === zone.owner)?.name || 'otra persona'}`}`));
    const controls = el('div', 'vpn-zone-power');
    controls.append(badge(state), power(item, item.enabled ? 'Encendida' : 'Apagada'));
    head.append(title, controls);
    const ip = el('div', 'vpn-zone-detail-ip');
    if (local) ip.append(el('span', '', 'Tu IP'), copyButton(local.address));
    if (local && !owned && zone.allowAddressRequests) ip.append(button('Solicitar otra IP', 'ghost', () => requestAddress(item, local)));
    if (error) ip.append(el('span', 'vpn-zone-status', error));

    const totals = el('dl', 'vpn-stats');
    const read = () => stats.get(zone.id) || {};
    totals.append(
      stat('Conectados', () => [`${read().connected ?? item.connectedPeers} de ${reachable(item).length}`]),
      stat('Recibido', () => [QP.fmtBytes(read().totalReceived), `Ahora ${speed(read().receiveRate)}`]),
      stat('Enviado', () => [QP.fmtBytes(read().totalSent), `Ahora ${speed(read().sendRate)}`]),
      stat('Uso total', () => [QP.fmtBytes((read().totalSent || 0) + (read().totalReceived || 0)), read().since ? `Desde el ${new Date(read().since).toLocaleDateString()}` : '']));
    const chart = trafficChart();
    watch(() => chart.update(read().receiveHistory || [], read().sendHistory || []));
    chart.figure.classList.toggle('hidden', state !== 'active');

    const tabs = el('div', 'vpn-tabs'), panel = el('div', 'vpn-tab-panel');
    tabs.setAttribute('role', 'tablist');
    tabs.setAttribute('aria-label', 'Apartados de la zona');
    panel.setAttribute('role', 'tabpanel');
    panel.id = 'vpnZonePanel';
    const choose = async name => {
      if (name !== tab && editing && !await QP.confirmAction({title: 'Hay cambios sin aplicar', message: 'Si sales del archivo se pierde lo que has escrito.', confirmLabel: 'Descartar'})) return;
      tab = name;
      render();
      detail.querySelector(`[data-tab=${name}]`)?.focus();
    };
    const names = [['devices', 'Equipos'], ['settings', 'Ajustes'], ['file', 'Archivo']];
    for (const [name, label] of names) {
      const item2 = button(label, 'ghost', () => choose(name));
      item2.dataset.tab = name;
      item2.setAttribute('role', 'tab');
      item2.setAttribute('aria-controls', panel.id);
      item2.setAttribute('aria-selected', String(tab === name));
      item2.tabIndex = tab === name ? 0 : -1;
      if (name === 'file' && item.fileChanged) item2.append(el('span', 'badge warn', 'Editado'));
      tabs.append(item2);
    }
    tabs.addEventListener('keydown', event => {
      const step = {ArrowLeft: -1, ArrowRight: 1}[event.key];
      if (!step) return;
      event.preventDefault();
      choose(names[(names.findIndex(([name]) => name === tab) + step + names.length) % names.length][0]);
    });
    panel.append(...(tab === 'settings' ? renderSettings(item) : tab === 'file' ? renderFile(item) : renderDevices(item, local)));
    detail.replaceChildren(back, head, ip, totals, chart.figure, tabs, panel);
  }

  function renderDevices(item, local) {
    const {zone, owned} = item;
    const devices = el('section', 'vpn-zone-devices');
    const head = el('div', 'vpn-zone-device-head');
    head.append(el('h3', '', `${zone.members.length} ${zone.members.length === 1 ? 'equipo' : 'equipos'}`));
    if (owned) head.append(button('Invitar', 'primary', () => invite(item)));
    devices.append(head);
    const lost = (item.settings?.peers || []).filter(peer => peer.routes?.length && !zone.members.some(member => member.identity === peer.identity));
    if (lost.length) {
      const row = el('div', 'vpn-zone-device');
      row.append(el('p', 'vpn-zone-status', `${lost.flatMap(peer => peer.routes).join(', ')} salía por un equipo que ya no es miembro. Ese tráfico está cortado.`),
        actions(button('Dejar de usarlo', '', () => guarded(async () => { await saveSettings(item, {...item.settings, peers: item.settings.peers.filter(peer => !lost.includes(peer))}); render(); }))));
      devices.append(row);
    }
    const visible = new Set(reachable(item).map(member => member.identity));
    for (const member of [...zone.members].sort((first, second) => (second === local) - (first === local))) devices.append(renderDevice(item, member, member === local, visible.has(member.identity)));
    const result = [devices];
    if (zone.kind === 0 && item.connectedPeers) result.push(el('p', 'vpn-zone-game-help', 'Si la partida no aparece, usa la IP del anfitrión.'));
    return result;
  }

  function renderDevice(item, member, isLocal, visible) {
    const {zone, owned} = item;
    const row = el('div', 'vpn-zone-device');
    const name = el('div'), line = el('small'), chips = el('div', 'vpn-chips');
    name.append(el('strong', '', member.name), line, chips);
    const usage = el('div', 'vpn-device-usage');
    const own = peerSettings(item, member.identity);
    watch(() => {
      const peer = peerStats(zone.id, member.identity), connected = !isLocal && (peer?.connected ?? item.connectedMembers.includes(member.identity));
      line.className = connected ? 'vpn-zone-connected' : '';
      line.textContent = isLocal ? 'Este equipo' : !visible ? 'Solo lo ve el propietario' : own.blocked ? 'Bloqueado en este equipo' :
        connected ? ['Conectado', peer?.rtt ? `${+peer.rtt.toFixed(peer.rtt < 10 ? 1 : 0)} ms` : '', peer?.mtu ? `MTU ${peer.mtu}` : ''].filter(Boolean).join(' · ') :
        peer?.lastSeen ? `Sin conexión · Visto ${ago(peer.lastSeen)}` : 'Sin conexión';
      const notes = [];
      if (!isLocal && visible) {
        if (own.until) notes.push([`Hasta ${new Date(own.until).toLocaleDateString()}`]);
        if (own.allow) notes.push([`Abre: ${accessName(own.allow)}`]);
        if (own.uploadLimit || own.downloadLimit) notes.push([`↓ ${bits(own.downloadLimit)} · ↑ ${bits(own.uploadLimit)}`]);
        if (own.from?.length) notes.push(['Red de origen fija']);
        for (const route of own.routes || []) {
          const name = route === everything ? 'Internet' : route, agreed = connected && covers(peer?.offers || [], route);
          notes.push([agreed ? `${name} sale por aquí` : connected ? `${name}: ${peer?.negotiated === false ? 'su versión no lo admite' : 'falta que lo comparta'}` : `${name}: cortado sin conexión`, agreed ? 'ok' : 'warn']);
        }
        if (connected && peer?.uses?.length) notes.push([`Usa ${peer.uses.map(route => route === everything ? 'tu Internet' : route).join(', ')}`]);
      }
      const text = JSON.stringify(notes);
      if (chips.dataset.notes !== text) { chips.dataset.notes = text; chips.replaceChildren(...notes.map(([label, kind = '']) => el('span', `badge ${kind}`.trim(), label))); }
      usage.textContent = isLocal || !visible ? '' : `↓ ${QP.fmtBytes(peer?.totalReceived)}  ↑ ${QP.fmtBytes(peer?.totalSent)}`;
      usage.title = connected ? `Ahora ↓ ${speed(peer?.receiveRate)} ↑ ${speed(peer?.sendRate)}` : '';
    });
    const controls = actions(copyButton(member.address));
    if (!isLocal && visible || owned) {
      const configure = button('Configurar', '', () => isLocal ? editSelf(item, member) : configurePeer(item, member));
      configure.setAttribute('aria-label', `Configurar ${member.name}`);
      controls.append(configure);
    }
    row.append(name, usage, controls);
    return row;
  }

  /** Si alguna de las redes contiene entera a route. El motor lo vuelve a comprobar; esto es para contarlo. */
  function covers(offers, route) {
    const parse = text => { const [address, length] = text.split('/'); return [address.split('.').reduce((value, part) => value * 256 + Number(part), 0), Number(length)]; };
    const [network, length] = parse(route);
    return offers.some(offer => { const [base, size] = parse(offer); return size <= length && Math.floor(network / 2 ** (32 - size)) === Math.floor(base / 2 ** (32 - size)); });
  }

  // ---- Un equipo ----
  function configurePeer(item, member) {
    const {zone, owned} = item, settings = item.settings, own = peerSettings(item, member.identity), peer = peerStats(zone.id, member.identity);
    const allowed = switchRow('Permitir la conexión', 'Si lo apagas, ni envía ni recibe nada de este equipo. En la zona sigue siendo miembro.', !own.blocked);
    const access = accessInput(own.allow ?? null, settings.allow);
    const down = limitInput('Bajada máxima (Mbit/s)', own.downloadLimit), up = limitInput('Subida máxima (Mbit/s)', own.uploadLimit);
    const pair = el('div', 'vpn-field-pair');
    pair.append(down.field, up.field);

    const routes = select(`Tráfico tuyo que pasa por ${member.name}`, [['none', 'Solo el de la zona'], ['all', 'Todo Internet (IPv4)'], ['some', 'Redes concretas']],
      !own.routes?.length ? 'none' : own.routes.length === 1 && own.routes[0] === everything ? 'all' : 'some');
    const routeList = input('Redes', 'textarea', {value: own.routes?.join('\n') || '', spellcheck: false, placeholder: '192.168.50.0/24', maxLength: 2000});
    const agreement = el('p', 'vpn-hint', !peer?.connected ? 'Se activará cuando se conecte y comparta esas redes contigo.' : !peer.negotiated ? 'Su versión de QuicNet no puede acordar redes: no saldrá nada por él hasta que se actualice.' :
      peer.offers.length ? `Ahora comparte contigo: ${peer.offers.map(route => route === everything ? 'todo Internet' : route).join(', ')}.` : 'Ahora no comparte ninguna red contigo. Tiene que permitirlo en su equipo.');
    const closed = el('p', 'vpn-hint', 'Solo pasa lo que aceptáis los dos. Si se corta, ese tráfico se detiene y no sale por fuera de la VPN.');
    const updateRoutes = () => { routeList.field.classList.toggle('hidden', routes.control.value !== 'some'); routeList.control.required = routes.control.value === 'some'; };
    routes.control.addEventListener('change', () => { if (routes.control.value === 'some' && !routeList.control.value) routeList.control.value = (peer?.offers || []).filter(route => route !== everything).join('\n'); updateRoutes(); });
    updateRoutes();

    const shareOwn = own.forward != null;
    const share = select('Redes tuyas que puede usar', [['inherit', `Las de la zona (${settings.forward?.length ? settings.forward.join(', ') : 'ninguna'})`], ['none', 'Ninguna'], ['some', 'Elegir para él']],
      !shareOwn ? 'inherit' : own.forward.length ? 'some' : 'none');
    const shareList = input('Redes que le compartes', 'textarea', {value: own.forward?.join('\n') || '', spellcheck: false, placeholder: '192.168.1.0/24', maxLength: 2000},
      `Escribe ${everything} para darle salida a Internet. Este equipo debe saber devolver ese tráfico (ruta de vuelta o NAT).`);
    const updateShare = () => { shareList.field.classList.toggle('hidden', share.control.value !== 'some'); shareList.control.required = share.control.value === 'some'; };
    share.control.addEventListener('change', updateShare);
    updateShare();

    const mtu = input('MTU entre los dos', 'input', {type: 'number', min: 1200, max: 9000, placeholder: 'Automático', value: own.mtu ?? ''},
      peer?.connected ? `Ahora: el tuyo ${peer.localMtu}, el suyo ${peer.remoteMtu}. Se usa el menor, ${peer.mtu}.` : 'Cada extremo calcula el suyo y se usa el menor de los dos.');
    const from = input('Solo desde estas redes', 'textarea', {value: own.from?.join('\n') || '', spellcheck: false, placeholder: '203.0.113.7 o 2001:db8::/32', maxLength: 2000},
      `Direcciones reales desde las que puede conectarse. Vacío, desde cualquiera.${peer?.endpoint ? ` Ahora está en ${peer.endpoint}.` : ''}`);
    const localDate = value => { const date = new Date(value); return new Date(date - date.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
    const until = input('Permitir hasta', 'input', {type: 'datetime-local', value: own.until ? localDate(own.until) : ''}, owned ? 'Al llegar la fecha deja de ser miembro. Vacío, sin fin.' : 'Al llegar la fecha se bloquea en este equipo. Vacío, sin fin.');

    const name = input('Nombre', 'input', {value: member.name, required: true, maxLength: 80}), address = input('IP en la zona', 'input', {value: member.address, required: true, spellcheck: false});
    const identity = el('p', 'vpn-hint');
    identity.append('Identidad ', copyButton(member.identity, 'Copiar identidad', `${member.identity.slice(0, 12)}…`));
    const member2 = owned ? [name.field, address.field, identity] : [identity];

    const usage = el('dl', 'vpn-stats vpn-peer-stats');
    const tile = (label, value, note = '') => { const box = el('div', 'vpn-stat'); box.append(el('dt', '', label), el('dd', '', value), el('small', '', note)); usage.append(box); };
    tile('Recibido', QP.fmtBytes(peer?.totalReceived), `Esta sesión ${QP.fmtBytes(peer?.received)}`);
    tile('Enviado', QP.fmtBytes(peer?.totalSent), `Esta sesión ${QP.fmtBytes(peer?.sent)}`);
    tile('Paquetes cortados', String((peer?.blockedPackets || 0) + (peer?.limitedPackets || 0) + (peer?.unagreedPackets || 0)),
      `${peer?.blockedPackets || 0} por acceso · ${peer?.limitedPackets || 0} por velocidad · ${peer?.unagreedPackets || 0} sin acuerdo`);

    const extra = el('div', 'vpn-dialog-extra');
    let dialog;
    const leave = action => () => { dialog.close(); action(); };
    extra.append(button('Poner consumo a cero', 'ghost', async event => {
      const target = event.currentTarget;
      target.disabled = true;
      try { await on(item, 'reset-usage', {identity: member.identity}); await refreshStats(); QP.toast('Consumo a cero'); } catch (error) { QP.toast(error.message, 'error'); target.disabled = false; }
    }));
    if (owned) extra.append(button('Invitación', 'ghost', leave(() => guarded(() => resend(item, member)))), button('Su archivo', 'ghost', leave(() => guarded(() => exportFor(item, member)))),
      button('Quitar de la zona', 'ghost danger', leave(() => removeMember(item, member))));

    dialog = modal(member.name, 'Guardar', [usage, allowed.field, ...access.fields, pair,
      section('Tráfico que va por fuera de la zona', [routes.field, routeList.field, agreement, closed, share.field, shareList.field], !!own.routes?.length || shareOwn),
      section('Conexión', [mtu.field, from.field, until.field], !!(own.mtu || own.from?.length || own.until)),
      section(owned ? 'Nombre, IP e identidad' : 'Identidad', member2), extra], async () => {
      const next = {identity: member.identity, blocked: !allowed.control.checked, until: until.control.value ? new Date(until.control.value).toISOString() : null, allow: access.read(),
        uploadLimit: up.read(), downloadLimit: down.read(), mtu: mtu.control.value ? Number(mtu.control.value) : null,
        routes: routes.control.value === 'all' ? [everything] : routes.control.value === 'some' ? networks(routeList.control.value) : [],
        forward: share.control.value === 'inherit' ? null : share.control.value === 'none' ? [] : networks(shareList.control.value), from: networks(from.control.value)};
      await saveSettings(item, {...settings, peers: [...settings.peers.filter(entry => entry.identity !== member.identity), next]});
      if (owned && (name.control.value.trim() !== member.name || address.control.value.trim() !== member.address))
        await on(item, 'reserve', {identity: member.identity, name: name.control.value.trim(), address: address.control.value.trim()});
      return () => render();
    }, {wide: true});
  }

  function editSelf(item, member) {
    const name = input('Nombre', 'input', {value: member.name, required: true, maxLength: 80, autofocus: true}), address = input('IP en la zona', 'input', {value: member.address, required: true, spellcheck: false});
    modal('Este equipo', 'Guardar', [name.field, address.field], async () => {
      await on(item, 'reserve', {identity: member.identity, name: name.control.value.trim(), address: address.control.value.trim()});
      return () => render();
    });
  }

  async function exportFor(item, member) {
    const config = await readConfig({id: item.zone.id, for: member.identity});
    const text = input('Contenido', 'textarea', {readOnly: true, value: config.text, rows: 14, spellcheck: false, className: 'input mono vpn-editor'});
    modal(`Archivo para ${member.name}`, 'Descargar', [el('p', '', 'Lleva su invitación y solo funciona en ese equipo. En el suyo se abre con Importar archivo.'), text.field], async () => {
      download(config.file, config.text);
    }, {wide: true, extra: [button('Copiar', 'ghost', () => copyText(config.text))]});
  }

  async function resend(item, member) {
    const result = await on(item, 'invite', {identity: member.identity, address: member.address});
    render();
    showInvitation(result.code, result.delivering ? member.name : '');
  }

  async function removeMember(item, member) {
    const confirmed = await QP.confirmAction({title: `Quitar a ${member.name}`, message: `El equipo perderá el acceso a ${item.zone.name}.`, confirmLabel: 'Quitar equipo', danger: true});
    if (confirmed) await guarded(async () => { await on(item, 'remove', {identity: member.identity}); render(true); });
  }

  // ---- Ajustes ----
  function renderSettings(item) {
    const {zone, owned, settings, mtu} = item;
    const rows = el('div', 'vpn-zone-options');
    const option = (title, value, control) => {
      const row = el('div', 'vpn-zone-option'), copy = el('div');
      copy.append(el('strong', '', title), el('p', '', value));
      row.append(copy, control);
      rows.append(row);
    };
    const edit = (label, action) => { const control = button('Cambiar', '', action); control.setAttribute('aria-label', label); return control; };
    const save = (next, size) => async () => { await saveSettings(item, {...settings, ...next()}, size?.() || 0); return () => render(); };

    option('Acceso a este equipo', `Los demás pueden abrir: ${accessName(settings.allow).toLowerCase()}. Cada equipo puede tener el suyo.`, edit('Cambiar el acceso a este equipo', () => {
      const access = accessInput(settings.allow);
      modal('Acceso a este equipo', 'Guardar', access.fields, save(() => ({allow: access.read()})));
    }));
    option('Velocidad máxima', settings.uploadLimit || settings.downloadLimit ? `Bajada ${bits(settings.downloadLimit)} · Subida ${bits(settings.uploadLimit)}, entre todos.` : 'Sin límite para el conjunto de la zona.', edit('Cambiar la velocidad máxima', () => {
      const down = limitInput('Bajada máxima (Mbit/s)', settings.downloadLimit), up = limitInput('Subida máxima (Mbit/s)', settings.uploadLimit, 'Se reparte entre todos los equipos. También puedes limitar a cada uno.');
      modal('Velocidad de la zona', 'Guardar', [down.field, up.field], save(() => ({downloadLimit: down.read(), uploadLimit: up.read()})));
    }));
    option('Redes que compartes', settings.forward?.length ? settings.forward.map(route => route === everything ? 'Internet' : route).join(', ') : 'Ninguna. Los demás solo llegan a este equipo.', edit('Cambiar las redes que compartes', () => {
      const list = input('Redes', 'textarea', {value: settings.forward?.join('\n') || '', spellcheck: false, placeholder: '192.168.1.0/24', autofocus: true, maxLength: 2000},
        `Una por línea. ${everything} es todo Internet. Cada miembro tiene que pedirla además en su equipo: si no, no pasa nada.`);
      modal('Redes que compartes', 'Guardar', [list.field, el('p', 'vpn-hint', 'Este equipo debe saber devolver ese tráfico (ruta de vuelta o NAT). QuicNet no configura NAT.')], save(() => ({forward: networks(list.control.value)})));
    }));
    option('MTU de la interfaz', `${mtu} bytes como máximo. Con cada equipo se usa el menor entre el tuyo y el suyo, y se ajusta solo.`, edit('Cambiar el MTU', () => {
      const size = input('MTU (1200 a 9000)', 'input', {type: 'number', min: 1200, max: 9000, required: true, value: mtu, autofocus: true}, '1420 sirve casi siempre. Cambiarlo corta un momento la zona.');
      modal('MTU de la interfaz', 'Guardar', [size.field], save(() => ({}), () => Number(size.control.value)));
    }));
    if (owned) {
      option('Nombre', zone.name, edit('Cambiar el nombre', () => {
        const name = input('Nombre de la zona', 'input', {required: true, maxLength: 80, autofocus: true, value: zone.name});
        modal('Cambiar nombre de la zona', 'Guardar nombre', [name.field], async () => { await on(item, 'rename', {name: name.control.value.trim()}); return () => render(true); });
      }));
      option('Los miembros pueden cambiar su IP', zone.allowAddressRequests ? 'Cualquiera puede pedir otra dirección libre y la recibe.' : 'Solo tú decides las direcciones.',
        toggle('Los miembros pueden cambiar su IP', zone.allowAddressRequests, async enabled => { await on(item, 'allow-address-requests', {enabled}); render(); }).field);
      option('Los miembros se ven entre sí', zone.isolated ? 'Cada uno solo se comunica contigo.' : 'Todos pueden comunicarse con todos.',
        toggle('Los miembros se ven entre sí', !zone.isolated, async enabled => { await on(item, 'isolate', {enabled: !enabled}); render(); }).field);
    }
    option('Consumo', 'Pone a cero los totales de esta zona en este equipo.', button('Poner a cero', '', async () => {
      if (await QP.confirmAction({title: 'Poner el consumo a cero', message: `Se pierden los totales de ${zone.name}.`, confirmLabel: 'Poner a cero'})) await guarded(async () => { await on(item, 'reset-usage'); await refreshStats(); });
    }));
    option(owned ? 'Eliminar la zona' : 'Salir de la zona', owned ? 'Los miembros conectados la pierden ahora. A los demás les caduca en un máximo de siete días.' : 'Para volver necesitarás otra invitación.',
      button(owned ? 'Eliminar' : 'Salir', 'danger', async () => {
        const confirmed = await QP.confirmAction({title: owned ? `Eliminar ${zone.name}` : `Salir de ${zone.name}`, message: owned ? 'Se borra de este equipo junto con su configuración y su consumo. No se puede deshacer.' : 'Se borran de este equipo la zona, su configuración y su consumo.',
          confirmLabel: owned ? 'Eliminar zona' : 'Salir de la zona', danger: true});
        if (confirmed) await guarded(async () => { await on(item, 'delete'); selectedId = null; render(true); });
      }));
    return [rows];
  }

  // ---- Archivo ----
  function renderFile(item) {
    const {zone} = item;
    const box = el('section', 'vpn-zone-file');
    const notice = el('p', 'vpn-file-notice hidden', 'Alguien ha editado este archivo fuera de QuicNet. No se aplica nada hasta que lo revises.');
    const text = input('Configuración de la zona', 'textarea', {spellcheck: false, rows: 18, className: 'input mono vpn-editor', disabled: true},
      'No contiene claves. Lo que empieza por # es un comentario y se conserva.');
    const path = el('p', 'vpn-hint');
    const review = button('Revisar cambios', 'primary', () => guarded(() => reviewConfig(text.control.value, config?.file)));
    const undo = button('Deshacer', '', async () => {
      if (!config?.changed) { editing = false; render(); return; }
      if (await QP.confirmAction({title: 'Descartar la edición', message: 'El archivo vuelve a la configuración que está en uso.', confirmLabel: 'Descartar'})) await guarded(async () => { await on(item, 'discard-file'); render(); });
    });
    review.disabled = undo.disabled = true;
    let config;
    const update = () => {
      editing = text.control.value !== config.text;
      review.disabled = undo.disabled = !editing && !config.changed;
    };
    text.control.addEventListener('input', update);
    readConfig({id: zone.id}).then(result => {
      config = result;
      text.control.value = config.text = config.text.replace(/\r\n/g, '\n');
      text.control.disabled = false;
      notice.classList.toggle('hidden', !config.changed);
      path.textContent = config.path;
      update();
    }).catch(error => status(error.message));
    const buttons = actions(review, undo, button('Descargar', '', () => config && download(config.file, text.control.value)), button('Copiar', '', () => copyText(text.control.value)));
    box.append(notice, text.field, buttons, path);
    return [box];
  }

  const levels = {add: '+', remove: '−', change: '•', warn: '!'};
  async function reviewConfig(config, file) {
    const preview = await QP.api('/api/vpn/zones/config', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({config, file})});
    confirmConfig(preview, config, file);
  }

  function confirmConfig(preview, config, file) {
    const list = el('ul', 'vpn-changes');
    for (const entry of preview.changes) {
      const line = el('li', entry.level);
      const mark = el('span', 'vpn-change-mark', levels[entry.level] || '•');
      mark.setAttribute('aria-hidden', 'true');
      line.append(mark, el('span', '', entry.text));
      list.append(line);
    }
    const title = {create: `Crear ${preview.name}`, join: `Unirme a ${preview.name}`, update: `Cambios en ${preview.name}`}[preview.kind];
    const label = {create: 'Crear zona', join: 'Unirme', update: 'Aplicar cambios'}[preview.kind];
    modal(title, label, [preview.changes.length ? list : el('p', '', 'No cambia nada de la configuración. Solo se guardan los comentarios.')], async () => {
      const result = await change('import', {id: preview.id || '00000000-0000-0000-0000-000000000000', revision: preview.revision, config, file});
      selectedId = result.id;
      editing = false;
      return () => render(true);
    }, {wide: true});
  }

  function importFile() {
    const picker = input('Archivo .conf', 'input', {type: 'file', accept: '.conf,.txt,text/plain', autofocus: true});
    const text = input('O pega aquí su contenido', 'textarea', {required: true, rows: 9, spellcheck: false, className: 'input mono vpn-editor', placeholder: '[Interface]\nName = Mi zona\nAddress = 10.0.1.1/24'});
    let name;
    picker.control.addEventListener('change', async () => {
      const [chosen] = picker.control.files;
      if (!chosen) return;
      if (chosen.size > 512 * 1024) { QP.toast('El archivo es demasiado grande.', 'error'); return; }
      name = chosen.name;
      text.control.value = await chosen.text();
    });
    modal('Importar una configuración', 'Revisar', [el('p', '', 'Con el archivo que te ha dado el dueño de una zona entras en ella. Uno tuyo crea la zona o la actualiza. Antes verás qué cambia.'), picker.field, text.field], async () => {
      const config = text.control.value;
      const preview = await QP.api('/api/vpn/zones/config', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({config, file: name})});
      return () => confirmConfig(preview, config, name);
    }, {wide: true});
  }

  // ---- Crear, unirse e invitar ----
  function createZone() {
    const name = input('Nombre de la zona', 'input', {required: true, maxLength: 80, placeholder: 'Por ejemplo, Juegos con amigos', autofocus: true});
    const subnet = input('Subred IPv4', 'input', {required: true, spellcheck: false, value: workspace?.suggestions?.[0] || profiles[0].example});
    const local = input('IP de este equipo', 'input', {spellcheck: false, placeholder: 'Asignación automática'});
    const access = accessInput('all');
    const kind = el('fieldset', 'vpn-zone-profiles');
    kind.append(el('legend', '', 'Tipo de zona'));
    let profile = 0, suggested = subnet.control.value;
    profiles.forEach(({name: title, hint, example}, index) => {
      const option = el('label', 'vpn-zone-profile'), radio = el('input');
      Object.assign(radio, {type: 'radio', name: 'zoneProfile', checked: index === 0});
      radio.addEventListener('change', () => {
        profile = index;
        const next = workspace?.suggestions?.[index] || example;
        if (subnet.control.value === suggested) subnet.control.value = next;
        suggested = next;
      });
      const words = el('span', '', title);
      words.append(el('small', '', hint));
      option.append(radio, words);
      kind.append(option);
    });
    modal('Crear una zona', 'Crear zona', [name.field, kind, subnet.field, section('Más opciones', [local.field, ...access.fields])], async () => {
      const result = await change('create', {name: name.control.value.trim(), kind: profile, subnet: subnet.control.value.trim(), address: local.control.value.trim(), access: access.read()});
      selectedId = result.id;
      tab = 'devices';
      return () => render(true);
    });
  }

  function joinZone() {
    const code = input('Código de invitación', 'textarea', {required: true, autofocus: true, spellcheck: false, maxLength: 125000});
    modal('Unirme a una zona', 'Revisar invitación', [code.field], async () => {
      const value = code.control.value.trim();
      const preview = await QP.api('/api/vpn/zones/invitation', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({code: value})});
      return () => {
        const owner = el('p', 'muted vpn-zone-invitation-owner');
        owner.append(el('span', '', `Propietario: ${preview.owner}`), el('code', 'mono', preview.ownerIdentity));
        const access = accessInput(preview.access || 'icmp');
        modal(`Unirme a ${preview.name}`, 'Aceptar invitación', [owner, el('p', '', `${preview.subnet} · Tu IP ${preview.address}`), ...access.fields], async () => {
          const result = await change('join', {code: value, access: access.read()});
          selectedId = result.id;
          tab = 'devices';
          return () => render(true);
        });
      };
    });
  }

  function invite(item) {
    const {zone} = item, known = new Set(zone.members.map(member => member.identity));
    const contacts = (workspace.contacts || []).filter(entry => !known.has(entry.identity));
    if (!contacts.length) { QP.toast(workspace.contacts?.length ? 'Todos tus contactos ya son miembros.' : 'Guarda primero un contacto para poder invitarlo.', 'warn'); return; }
    const contact = select('Equipo', contacts.map(entry => [entry.identity, entry.name]), contacts[0].identity);
    contact.control.required = contact.control.autofocus = true;
    const address = input('Reservar IP (opcional)', 'input', {spellcheck: false, placeholder: 'Asignación automática'});
    modal(`Invitar a ${zone.name}`, 'Generar invitación', [contact.field, address.field], async () => {
      const result = await on(item, 'invite', {identity: contact.control.value, address: address.control.value.trim()});
      const name = contact.control.selectedOptions[0].textContent;
      return () => { render(); showInvitation(result.code, result.delivering ? name : ''); };
    });
  }

  function showInvitation(value, delivering) {
    const sent = delivering ? [el('p', '', `Se la hemos enviado a ${delivering}. Entrará sola o tendrá que aceptarla, según sus permisos. Te avisaremos de la respuesta.`)] : [];
    const code = input(delivering ? 'Código, por si no le llega' : 'Código para compartir con el equipo invitado', 'textarea', {readOnly: true, value});
    modal(delivering ? 'Invitación enviada' : 'Invitación preparada', 'Copiar invitación', [...sent, code.field], async () => {
      try { await navigator.clipboard.writeText(value); }
      catch { code.control.select(); throw new Error('Selecciona el código y cópialo manualmente.'); }
      return () => QP.toast('Invitación copiada');
    });
  }

  function requestAddress({zone}, member) {
    const address = input('IP que quieres reservar', 'input', {required: true, autofocus: true, spellcheck: false, value: member.address});
    const hint = el('p', 'muted', 'El propietario debe estar conectado y la dirección debe estar libre.');
    modal('Solicitar otra IP', 'Solicitar IP', [hint, address.field], async () => {
      await change('request-address', {id: zone.id, revision: zone.revision, address: address.control.value.trim()});
      return () => { render(true); QP.toast('IP reservada'); };
    });
  }
})();
