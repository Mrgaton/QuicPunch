let dashboardStatus = null;
let dashboardBusy = false;
const networkServiceChanges = new Map();
const discoveryChanges = new Set();
let savedPeerEditingHash = null, savedOriginal, savedOpener;
function savedVersion(item) {
  if (!item) return null;
  return JSON.stringify([item.name,item.networkType,item.addresses,item.onionAddress,
    item.ports || item.portArray,item.portMode,!!item.autoConnect,!!item.lockEndpoints,!!item.continuousWanSearch]);
}
function summarizeSavedDestination() {
  const preview = byId('savedDestination');
  const tor = byId('savedNetworkType').value === 'Tor';
  const address = byId(tor ? 'savedOnion' : 'savedAddresses').value.trim().replace(/\s+/g, ', ');
  const ports = byId('savedPorts').value.trim();
  preview.textContent = address ? 'Destino que se guardará · ' + address + (ports ? ' · Puertos ' + ports : '') : '';
}
let savedPeerSaving = false;
let listenerPortDirty = false;
let listenerPortBusy = false;
let tokenInputRevision = 0;
let currentStunData = { exactMappings: [], ports: [] };
const diagnosticNumber = new Intl.NumberFormat('es-ES', { maximumFractionDigits: 2 });

const APP_DEFS = [
  { key: 'chat', label: 'Mensajes', href: '/chat.html' },
  { key: 'voice', label: 'Llamadas', href: '/call.html' },
  { key: 'lan', label: 'Red privada', href: '/vpn.html' },
  { key: 'speedtest', label: 'Velocidad', href: '/speedtest.html' },
  { key: 'virtual-disk', label: 'Disco virtual', href: '/virtual-disk.html' },

];

const NETWORK_TYPES = ['Wan', 'Tor'];

document.addEventListener('DOMContentLoaded', () => {
  byId('copyWanInline').addEventListener('click', event => copyConnectionCode('wan', event.currentTarget));
  byId('copyTorInline').addEventListener('click', event => copyConnectionCode('tor', event.currentTarget));
  for (const button of document.querySelectorAll('[data-connection-code]')) {
    button.addEventListener('click', () => QP.openContactInvitation(button, {view:'own', network:button.dataset.connectionCode}));
  }
  byId('connectTokenBtn').addEventListener('click', connectToken);
  byId('activateTokenTransport').addEventListener('click', async () => {
    const button = byId('activateTokenTransport');
    const mode = button.dataset.mode;
    button.disabled = true;
    try { if (await QP.connectionModes.request(mode)) { button.hidden = true; await connectToken(); } }
    finally { button.disabled = false; }
  });
  byId('tokenInput').addEventListener('input', () => {
    tokenInputRevision++;
    byId('connectTokenBtn').textContent = 'Buscar contacto';
    byId('reviewInvitation').hidden = true;
    byId('activateTokenTransport').hidden = true;
    byId('tokenInput').removeAttribute('aria-invalid');
    if (!byId('connectTokenBtn').disabled) QP.setText('connectFeedback', '');
  });
  byId('discoveryToggle').addEventListener('change', e => setDiscovery(e.target.checked, 'wan'));
  byId('torDiscoveryToggle')?.addEventListener('change', e => setDiscovery(e.target.checked, 'tor'));
  byId('homeWanToggleBtn')?.addEventListener('click', () => setWan(!(dashboardStatus?.wan?.desiredEnabled ?? dashboardStatus?.wan?.isStarted ?? true)));
  byId('homeTorToggleBtn')?.addEventListener('click', () => setTor(!(dashboardStatus?.tor?.desiredEnabled ?? dashboardStatus?.tor?.isStarted ?? false)));
  byId('torNewNymBtn').addEventListener('click', newTorCircuits);
  byId('applyPortBtn').addEventListener('click', applyListenerPort);
  byId('listenerPortInput').addEventListener('input', () => {
    listenerPortDirty = byId('listenerPortInput').value !== String(dashboardStatus?.node?.listenerPort || '');
    byId('listenerPortInput').removeAttribute('aria-invalid');
    byId('listenerPortFeedback').textContent = listenerPortDirty ? 'Cambio sin aplicar. Pulsa Aplicar para guardar este puerto.' : '';
    byId('discardPortBtn').hidden = !listenerPortDirty;
  });
  byId('listenerPortInput').addEventListener('keydown', event => {
    if (event.key === 'Enter') { event.preventDefault(); applyListenerPort(); }
  });
  byId('discardPortBtn').addEventListener('click', () => {
    if (listenerPortBusy) return;
    listenerPortDirty = false;
    byId('listenerPortInput').value = String(dashboardStatus?.node?.listenerPort || '');
    byId('listenerPortInput').removeAttribute('aria-invalid');
    byId('listenerPortFeedback').textContent = 'Cambio descartado.';
    byId('discardPortBtn').hidden = true;
    byId('listenerPortInput').focus();
  });
  byId('tokenInput').addEventListener('keydown', e => { if (e.key === 'Enter') connectToken(); });
  byId('pasteClipboardBtn')?.addEventListener('click', () => detectClipboardToken(true));
  byId('openUntrustedBtn')?.addEventListener('click', () => {
    document.querySelector('[data-contact-filter="review"]')?.click();
  });
  byId('closeSavedPeerModalBtn').addEventListener('click', closeSavedPeerEditor);
  byId('cancelSavedPeerBtn').addEventListener('click', closeSavedPeerEditor);
  byId('saveSavedPeerBtn').addEventListener('click', saveSavedPeerEditor);
  byId('savedAutoConnect').addEventListener('change', updateSavedContinuousWanOption);
  byId('savedNetworkType').addEventListener('change', updateSavedEndpointFields);
  byId('savedAddressMode').addEventListener('change', updateSavedEndpointFields);
  byId('savedPortMode').addEventListener('change', updateSavedEndpointFields);
  byId('savedPeerModal').addEventListener('click', e => { if (e.target === byId('savedPeerModal')) closeSavedPeerEditor(); });
  byId('openStunModalBtn')?.addEventListener('click', openStunModal);
  byId('closeStunModalBtn')?.addEventListener('click', closeStunModal);
  byId('copyAllStunBtn')?.addEventListener('click', copyAllStunMappings);
  byId('stunModal')?.addEventListener('click', event => {
    if (event.target !== event.currentTarget) return;
    const bounds = event.currentTarget.getBoundingClientRect();
    if (event.clientX < bounds.left || event.clientX > bounds.right ||
        event.clientY < bounds.top || event.clientY > bounds.bottom) closeStunModal();
  });
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape') {
      if (!byId('savedPeerModal').classList.contains('hidden')) closeSavedPeerEditor();
    }
  });

  if (window.QP && typeof QP.on === 'function') {
    QP.on('status_updated', status => {
      dashboardStatus = status;
      renderDashboard(dashboardStatus);
    });
    QP.on('view_changed', data => {
      if (data && data.page === 'dashboard') {
        if (QP.state && QP.state.status) {
          dashboardStatus = QP.state.status;
          renderDashboard(dashboardStatus);
        } else {
          refreshDashboard();
        }
      }
    });
  }

  if (window.QP && QP.state && QP.state.status) {
    dashboardStatus = QP.state.status;
    renderDashboard(dashboardStatus);
  } else {
    refreshDashboard();
  }

});

function byId(id) { return document.getElementById(id); }
function fullToken(raw) { const value = String(raw || '').trim(); return !value ? '' : (value.toUpperCase().startsWith('QP://') ? value : `QP://${value}`); }
async function copyConnectionCode(service, opener) {
  const token = fullToken(dashboardStatus?.node?.[service + 'Token']);
  if (!token || await QP.copy(token)) return;
  QP.openContactInvitation(opener, {view:'own', network:service});
  QP.invitationCodes.selectOwnCode();
}
function formatPeerPorts(peer) { return QP.formatPorts(peer.ports || peer.portArray, peer.portMode); }

async function refreshDashboard() {
  if (dashboardBusy) return;
  dashboardBusy = true;
  try {
    dashboardStatus = await (QP.getStatus ? QP.getStatus(true) : QP.api('/api/status'));
    renderDashboard(dashboardStatus);
  } catch (e) { QP.toast(e.message, 'error'); }
  finally { dashboardBusy = false; }
}

function renderDashboard(s) {
  const torOnly = s.wan?.desiredEnabled === false && s.tor?.desiredEnabled === true;
  QP.setText('nodeName', (torOnly ? s.node?.torProfileName || s.node?.torName : s.node?.name) || 'Este dispositivo');
  QP.setText('nodeNetwork', ({Static:'Dirección y puerto estables', DynamicPort:'Puerto variable', DynamicAddress:'Dirección variable',
    DynamicPortAndAddress:'Dirección y puerto variables', Tor:'Tor', Unknown:'Sin determinar'})[s.node?.networkType] || s.node?.networkType || 'Sin determinar');
  if (!listenerPortDirty && !listenerPortBusy && document.activeElement !== byId('listenerPortInput')) byId('listenerPortInput').value = String(s.node?.listenerPort || '');
  const wanMetaEl = byId('wanMeta');
  if (wanMetaEl) {
    wanMetaEl.textContent = wanStatusText(s);
    const action=byId('wanErrorLogs');
    action.hidden=!s.wan?.lastError;
    action.onclick = openRecentEvents;
  }
  QP.setText('discoveryMeta', discoveryStatusText(s.discovery?.wan || s.discovery, s.wan));
  QP.setText('torDiscoveryMeta', s.discovery?.tor?.desiredEnabled ? discoveryStatusText(s.discovery.tor, s.tor) : '');
  const torMetaEl = byId('torMeta');
  if (torMetaEl) {
    torMetaEl.textContent = torStatusText(s);
    const action=byId('torErrorLogs');
    action.hidden=!s.tor?.lastError;
    action.onclick = openRecentEvents;
  }
  QP.invitationCodes.render(s);
  renderHomeServiceControls(s);
  byId('discoveryToggle').checked = !!(s.discovery?.wan?.desiredEnabled ?? s.discovery?.desiredEnabled);
  byId('discoveryToggle').disabled = networkServiceChanges.has('wan') || discoveryChanges.has('wan') || (!byId('discoveryToggle').checked && s.wan?.isStarted === false && !s.wan?.desiredEnabled);
  if (byId('torDiscoveryToggle')) {
    byId('torDiscoveryToggle').checked = !!s.discovery?.tor?.desiredEnabled;
    byId('torDiscoveryToggle').disabled = networkServiceChanges.has('tor') || discoveryChanges.has('tor') || (!byId('torDiscoveryToggle').checked && s.tor?.isStarted === false && !s.tor?.desiredEnabled);
  }

  renderStun(s.stun || {}, s.node || {});

  renderQuicTelemetry(s);
  // A call that rings has its own card on every page.
  renderRequests((s.pendingPetitions || []).filter(request => request.notify === false || !/voice|call/i.test(request.protocolName || '')), s);
  renderLogs(s.logs || []);
}

function cleanInlineError(err, maxLen = 65) {
  if (!err) return '';
  let str = String(err).trim();
  if (str.includes('Last error:')) {
    str = str.substring(str.lastIndexOf('Last error:') + 'Last error:'.length).trim();
  }
  const nl = str.indexOf('\n');
  if (nl > 0) str = str.substring(0, nl).trim();
  return str.length > maxLen ? str.substring(0, maxLen) + '…' : str;
}

function wanStatusText(s) {
  if (s.wan?.isStarted) return `Activo · puerto ${s.node?.listenerPort || s.wan?.port || '—'}`;
  if (s.wan?.lastError) return `Error · ${cleanInlineError(s.wan.lastError)}`;
  if (s.wan?.desiredEnabled) return 'Iniciando…';
  return 'Detenido';
}

function discoveryStatusText(d, parentService) {
  if (d?.running) return `Activo · ${d.connectedRelays}/${d.relayCount} relays`;
  
  // If parent transport (WAN or Tor) is explicitly stopped/disabled, discovery cannot run
  const isParentInactive = parentService && (!parentService.isStarted && !parentService.desiredEnabled);
  const isServiceDetenido = d?.serviceRunning === false && d?.serviceDesiredEnabled === false;
  if (isParentInactive || isServiceDetenido) return 'Detenido (servicio inactivo)';

  if (d?.desiredEnabled) {
    if (parentService && !parentService.isStarted && parentService.desiredEnabled) {
      return 'Esperando a que se inicie la conexión…';
    }
    return 'Iniciando…';
  }
  return 'Detenido';
}

function torStatusText(s) {
  if (s.tor?.isStarted) return `Activo · ${{Direct: 'Directa', Snowflake: 'Snowflake', Obfs4: 'obfs4'}[s.tor.activeTransport] || 'Tor'} · SOCKS ${s.tor.socksPort || '—'} · virtual ${s.tor.virtualPort || '—'}`;
  if (s.tor?.lastError) return `Error · ${cleanInlineError(s.tor.lastError)}`;
  if (s.tor?.desiredEnabled) {
    const status = s.tor.bootstrapStatus || '';
    const isGeneric = !status || status === 'Bootstrapping...' || status === 'Not initialized';
    if (s.tor.bootstrapProgress > 0) {
      if (!isGeneric) {
        if (status.startsWith('Bootstrapped ')) {
          return `Iniciando · ${status}`;
        }
        return `Iniciando · ${s.tor.bootstrapProgress}% · ${status}`;
      }
      return `Iniciando · ${s.tor.bootstrapProgress}%`;
    }
    if (!isGeneric) {
      return `Iniciando · ${status}`;
    }
    return 'Iniciando…';
  }
  return 'Detenido';
}

function renderStun(stun, node) {
  const previous = currentStunData;
  const publicAddresses = (stun.publicAddresses || []).filter(Boolean);
  const exact = (stun.exactMappings || []).filter(Boolean).map(item => {
    if (typeof item !== 'string') {
      const {address, port} = item;
      const host = address?.includes(':') ? `[${address}]` : address;
      return {address, port, endpoint: item.endpoint || `${host}:${port}`, hits: Number(item.hits) || 1};
    }
    const endpoint = /^(.*):(\d+)$/.exec(item);
    return {endpoint: item, address: endpoint?.[1].replace(/^\[|\]$/g, '') || item, port: endpoint?.[2], hits: 1};
  });
  currentStunData = {
    exactMappings: exact,
    ports: stun.ports || node.ports || [],
    portMode: stun.portMode || node.portMode || null
  };

  QP.setText('stunPorts', stun.portDisplay || formatPeerPorts(currentStunData));
  QP.setText('stunServerCount', String(stun.serverCount ?? 0));
  const hits = exact.reduce((total, item) => total + item.hits, 0);
  QP.setText('stunOverview', exact.length
    ? `${stunResponseCount(hits)} · ${exact.length} ${exact.length === 1 ? 'extremo observado' : 'extremos observados'}`
    : 'Sin respuestas de servidores STUN');
  renderStunValues('stunAddresses', publicAddresses.map(address => [address]), 'Aún no se han detectado direcciones.');
  renderStunValues('localAddresses', (stun.localAddresses || []).filter(Boolean).map(address => [address]), 'No hay direcciones locales disponibles.');
  renderStunValues('stunMappings', exact.map(({endpoint, hits}) => [endpoint, stunResponseCount(hits)]), 'Todavía no hay mapeos STUN.');
  const openButton = byId('openStunModalBtn');
  if (openButton) openButton.disabled = !exact.length;

  if (byId('stunModal')?.open &&
      JSON.stringify(previous) !== JSON.stringify(currentStunData)) renderStunModalList();
}

function stunResponseCount(hits) { return `${hits} ${hits === 1 ? 'respuesta' : 'respuestas'}`; }

function renderStunValues(id, entries, emptyMessage) {
  const list = byId(id);
  if (!list) return;
  const signature = JSON.stringify(entries);
  if (list.dataset.signature === signature) return;
  list.dataset.signature = signature;
  const rows = entries.map(([value, description]) => {
    const row = QP.el('li', '');
    row.append(QP.el('code', '', value));
    if (description) row.append(QP.el('span', 'stun-response-count', description));
    return row;
  });
  list.replaceChildren(...(rows.length ? rows : [QP.el('li', 'diagnostics-empty', emptyMessage)]));
}

function normalizeProtocolName(name) {
  const n = String(name || '').toLowerCase();
  if (n.includes('chat')) return 'chat';
  if (n.includes('voice') || n.includes('call')) return 'voice';
  if (n.includes('lan') || n.includes('vpn')) return 'lan';
  if (n.includes('speed') || n.includes('bench')) return 'speedtest';
  if (n.includes('quicwatch')) return 'watch';
  if (n.includes('disco virtual') || n.includes('virtual disk')) return 'virtual-disk';
  if (n.includes('clip')) return 'clipboard';
  return n.replace(/[^a-z0-9]+/g, '-') || 'protocol';
}

// Se conservan las filas que siguen pendientes: un aviso de estado no puede borrar lo que se está eligiendo.
function renderRequests(items, snapshot) {
  const panel = byId('requestsPanel'), list = byId('requestsList');
  panel.classList.toggle('hidden', !items.length);
  const known = new Map([...list.children].map(row => [row.dataset.request, row]));
  for (const [id, row] of known) if (!items.some(item => item.requestId === id)) row.remove();
  for (const item of items) {
    const row = known.get(item.requestId);
    if (row) QP.identity.updateCapsule(row.querySelector('.ci'), requestPeer(item, snapshot), {snapshot});
    else list.append(createRequestRow(item, snapshot));
  }
}

function requestPeer(item, snapshot) {
  return QP.identity.findPeer(item.peerId, snapshot) || {id: item.peerId, name: item.peerName || 'Contacto'};
}

function createRequestRow(item, snapshot) {
  const row = QP.el('div', 'petition-row');
  row.dataset.request = item.requestId;
  const peer = requestPeer(item, snapshot);
  const legacy = normalizeProtocolName(item.protocolName) === 'watch';
  const copy = QP.el('div', 'peer-copy');
  const title = QP.el('div', 'peer-meta', legacy ? 'Invitación a una sala anterior. Puedes rechazarla o dejar que caduque.' : item.protocolName || item.protocolId);
  copy.append(QP.identity.createCapsule(peer, {snapshot, size: 'compact'}), title);
  if (item.detail) copy.append(QP.el('p', 'petition-detail', item.detail));
  const actions = QP.el('div', 'row-actions');
  let remember = null;
  const answer = accept => respondPetition(item, accept, remember?.value || 'once');
  if (item.canRemember) {
    const field = QP.el('label', 'petition-remember');
    const warning = QP.el('p', 'petition-warning');
    remember = QP.el('select', 'select');
    for (const [value, text] of [['once', 'Solo esta vez'], ['hour', 'Durante 1 hora'], ['always', 'Siempre']]) {
      const option = QP.el('option', '', text);
      option.value = value;
      remember.append(option);
    }
    remember.addEventListener('change', () => {
      const info = QP.permissions.capability(item.capability);
      warning.textContent = remember.value !== 'once' && info && info.risk !== 'low' ? 'Si aceptas: ' + info.warning : '';
    });
    field.append(QP.el('span', '', 'Responder así'), remember);
    actions.append(field);
    row.append(warning);
  }
  void QP.permissions.load().then(() => {
    const info = QP.permissions.capability(item.capability);
    if (info && !legacy) title.textContent = item.detail ? info.name : info.name + ' · ' + info.summary;
  }).catch(() => {});
  if (!legacy) actions.append(QP.button(item.capability === 'vpn' ? 'Unirme' : item.capability === 'audio.listen' || item.capability?.startsWith('clipboard.') ? 'Permitir' : 'Aceptar y abrir', 'green', () => answer(true)));
  actions.append(QP.button('Rechazar', 'danger', () => answer(false)));
  row.prepend(copy, actions);
  return row;
}

function openRecentEvents() {
  window.DiagnosticEvents?.showRecent();
  QP.navigate('settings', '/settings.html?section=diagnostics&tab=tab-activity-logs');
}

function renderLogs(logs) {
  window.DiagnosticEvents?.update(logs);
}

function openSavedPeerEditor(item = null, editConnection = false) {
  if (savedPeerSaving) return;
  savedOpener = document.activeElement;
  savedPeerEditingHash = item?.certHash || null;
  savedOriginal = savedVersion(item);
  const known = dashboardStatus?.peers?.find(p => p.certHash === savedPeerEditingHash);
  const observed = known?.remoteEndPoint || known?.remoteEndpoint || known?.address;
  byId('savedObserved').textContent = observed && typeof observed === 'string' ? 'Última dirección observada · ' + observed : '';
  byId('savedPeerModalTitle').textContent = item ? 'Editar contacto' : 'Añadir contacto';
  byId('savedName').value = item?.name || '';
  byId('savedCertHash').value = item?.certHash || '';
  byId('savedCertHash').readOnly = !!item;
  const addresses = item?.addresses || [];
  byId('savedAddresses').value = addresses.join('\n');
  byId('savedAddressMode').value = addresses.length > 1 ? 'Multiple' : 'Single';
  byId('savedOnion').value = item?.onionAddress || '';
  const ports = item ? (item.ports || item.portArray || []) : [443];
  const portMode = item?.portMode === 'Range' && ports.length === 2 ? 'Range' : ports.length > 1 ? 'Multiple' : 'Single';
  byId('savedPortMode').value = portMode;
  byId('savedPorts').value = ports.join(portMode === 'Range' ? '-' : ', ');
  byId('savedNetworkType').value = NETWORK_TYPES.includes(item?.networkType) ? item.networkType : (item?.onionAddress ? 'Tor' : 'Wan');
  byId('savedNetworkType').disabled = !!item;
  byId('savedAutoConnect').checked = item ? !!item.autoConnect : true;
  byId('savedContinuousWanSearch').checked = !!item?.continuousWanSearch;
  byId('savedLockEndpoints').checked = !!item?.lockEndpoints;
  byId('savedPeerAdvanced').open = editConnection || (!item && byId('savedNetworkType').value !== 'Tor');
  updateSavedEndpointFields();
  byId('savedPeerModalError').classList.add('hidden');
  byId('savedPeerModalError').textContent = '';
  byId('savedPeerModal').classList.remove('hidden');
  byId('savedPeerModal').oninput = summarizeSavedDestination;
  summarizeSavedDestination();
  const firstField = editConnection ? (item.onionAddress ? 'savedOnion' : 'savedAddresses') : item ? 'savedName' : 'savedCertHash';
  setTimeout(() => byId(firstField).focus(), 0);
}

function updateSavedEndpointFields() {
  const tor = byId('savedNetworkType').value === 'Tor';
  byId('savedOnionField').hidden = !tor;
  byId('savedAddressFields').hidden = tor;
  const multipleIps = byId('savedAddressMode').value === 'Multiple';
  byId('savedAddresses').placeholder = multipleIps ? '203.0.113.10\n2001:db8::20' : '203.0.113.10';
  byId('savedAddressesHelp').textContent = multipleIps
    ? 'Separa las direcciones IPv4 o IPv6 por comas o saltos de línea.'
    : 'Introduce una dirección IPv4 o IPv6.';
  const portHints = {
    Single: ['443', 'Un número del 1 al 65535.'],
    Multiple: ['5000, 5002', 'De 2 a 8 puertos distintos, separados por comas.'],
    Range: ['5000-5010', 'Primer y último puerto, en orden ascendente. Por ejemplo, 5000-5010.']
  };
  const [placeholder, hint] = portHints[byId('savedPortMode').value];
  byId('savedPorts').placeholder = placeholder;
  byId('savedPortsHelp').textContent = hint;
  updateSavedContinuousWanOption();
}

function updateSavedContinuousWanOption() {
  const tor = byId('savedNetworkType').value === 'Tor';
  byId('savedContinuousWanOption').hidden = tor;
  byId('savedContinuousWanSearch').disabled = tor || !byId('savedAutoConnect').checked;
}

function closeSavedPeerEditor() {
  if (savedPeerSaving) return;
  byId('savedPeerModal').classList.add('hidden'); savedPeerEditingHash = null;
  if (savedOpener?.isConnected) savedOpener.focus({preventScroll:true});
}

async function saveSavedPeerEditor() {
  if (savedPeerSaving) return;
  const certHash = byId('savedCertHash').value.trim();
  if (savedPeerEditingHash && Array.isArray(dashboardStatus?.savedPeers)) {
    const current = dashboardStatus.savedPeers.find(p => p.certHash === savedPeerEditingHash);
    if (!current) return showSavedError('Este contacto ya no está guardado. Cierra la ficha y revisa la lista.');
    if (savedVersion(current) !== savedOriginal) {
      const version = savedVersion(current);
      const confirmed = await QP.confirmAction({
        title:'La ficha cambió mientras la editabas',
        message:'El destino guardado ahora es ' + (current.onionAddress || current.addresses?.join(', ') || 'desconocido') +
          '. ' + byId('savedDestination').textContent + '. También se sustituirán los ajustes de conexión.',
        confirmLabel:'Guardar mis cambios', cancelLabel:'Seguir revisando'
      });
      if (!confirmed || savedPeerEditingHash !== certHash || savedPeerSaving) return;
      savedOriginal = version;
      return saveSavedPeerEditor();
    }
  }
  const portsRaw = byId('savedPorts').value.trim();
  if (!certHash) return showSavedError('Introduce la huella del certificado del contacto.');

  const networkType = byId('savedNetworkType').value;
  const tor = networkType === 'Tor';
  const onionAddress = tor ? byId('savedOnion').value.trim() : '';
  if (tor && !onionAddress) return showSavedError('Introduce la dirección .onion del contacto Tor.', 'savedOnion');
  const addressMode = byId('savedAddressMode').value;
  const addresses = byId('savedAddresses').value.trim();
  const addressCount = new Set(addresses.split(/[\s,;]+/).filter(Boolean)).size;
  if (!tor && (addressMode === 'Single' ? addressCount !== 1 : addressCount < 2)) {
    return showSavedError(addressMode === 'Single' ? 'Introduce una dirección IP.' : 'Introduce al menos dos direcciones IP distintas.', 'savedAddresses');
  }

  const portMode = byId('savedPortMode').value;
  let ports;
  try {
    if (portMode === 'Range') {
      const bounds = /^(\d+)\s*[-–]\s*(\d+)$/.exec(portsRaw);
      if (!bounds || Number(bounds[1]) >= Number(bounds[2]))
        throw new Error('Introduce un rango de puertos en orden ascendente, por ejemplo 5000-5010.');
      ports = QP.parsePorts(bounds.slice(1).join(','));
    } else {
      if (portMode === 'Single' && !/^\d+$/.test(portsRaw))
        throw new Error('Introduce un solo puerto, por ejemplo 443.');
      if (portMode === 'Multiple' && /[-–]/.test(portsRaw))
        throw new Error('Escribe los puertos de la lista separados por comas. Para un intervalo, elige Rango de puertos.');
      ports = QP.parsePorts(portsRaw);
      if (portMode === 'Multiple' && (ports.length < 2 || ports.length > 8))
        throw new Error('Introduce de 2 a 8 puertos distintos.');
    }
  } catch (error) {
    return showSavedError(error.message, 'savedPorts');
  }

  const payload = {
    certHash,
    name: byId('savedName').value.trim(),
    addresses,
    addressMode: tor ? undefined : addressMode,
    onionAddress,
    ports,
    portMode,
    networkType,
    lockEndpoints: byId('savedLockEndpoints').checked,
    autoConnect: byId('savedAutoConnect').checked,
    continuousWanSearch: !byId('savedContinuousWanOption').hidden && byId('savedContinuousWanSearch').checked
  };
  const modal = byId('savedPeerModal');
  const card = modal.querySelector('.modal-card');
  const controls = [...modal.querySelectorAll('input, select, textarea, button')];
  const previousDisabled = controls.map(control => control.disabled);
  savedPeerSaving = true;
  controls.forEach(control => { control.disabled = true; });
  card.setAttribute('aria-busy', 'true');
  card.tabIndex = -1; card.focus({preventScroll:true});
  byId('saveSavedPeerBtn').textContent = 'Guardando…';
  byId('savedPeerModalError').classList.add('hidden');
  try {
    await QP.api('/api/saved-peer-update', { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(payload) });
    QP.toast(savedPeerEditingHash ? 'Contacto guardado actualizado' : 'Contacto añadido');
    savedPeerSaving = false;
    closeSavedPeerEditor();
    refreshDashboard();
  } catch (e) { showSavedError(e.message); }
  finally {
    savedPeerSaving = false;
    controls.forEach((control, index) => { control.disabled = previousDisabled[index]; });
    card.setAttribute('aria-busy', 'false');
    byId('saveSavedPeerBtn').textContent = 'Guardar cambios';
    if (!modal.classList.contains('hidden') && document.activeElement === card) byId('saveSavedPeerBtn').focus();
  }
}

function showSavedError(message, field) {
  const error = byId('savedPeerModalError');
  error.textContent = message;
  error.classList.remove('hidden');
  if (field === 'savedAddresses' || field === 'savedPorts') byId('savedPeerAdvanced').open = true;
  if (field) byId(field).focus();
}

async function toggleSavedAutoConnect(certHash, autoConnect, continuousWanSearch) {
  try {
    await QP.api('/api/toggle-saved-peer-autoconnect', {
      method: 'POST', headers: {'Content-Type': 'application/json'},
      body: JSON.stringify({certHash, autoConnect, continuousWanSearch})
    });
  } catch (error) { QP.toast(error.message, 'error'); }
  await refreshDashboard();
}
async function deleteSavedPeer(item) {
  const network = item.isTor || item.networkType === 'Tor' || item.onionAddress ? 'Tor' : 'WAN';
  if (!await QP.confirmAction({
    title: '¿Eliminar el contacto guardado?',
    message: `Se eliminará «${item.name || 'Contacto guardado'}» (${network}) de este dispositivo. Perderá la confianza y los permisos, y tendrás que volver a invitarlo.`,
    confirmLabel: 'Eliminar contacto',
    danger: true
  })) return;
  try {
    const result = await QP.api('/api/saved-peer-delete', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({certHash:item.certHash})});
    QP.toast(result?.removed === false ? 'El contacto ya no estaba guardado.' : 'Contacto eliminado');
  } catch (error) { QP.toast(error.message, 'error'); }
  refreshDashboard();
}

async function setDiscovery(enabled, type = 'wan') {
  if (discoveryChanges.has(type)) return;
  discoveryChanges.add(type);
  const toggle = byId(type === 'tor' ? 'torDiscoveryToggle' : 'discoveryToggle');
  if (toggle) {toggle.disabled = true; if (type === 'tor' && enabled) toggle.checked = false;}
  try {
    const request = {enabled, type};
    if (type === 'wan' && enabled) request.acknowledgeWanPrivacyRisk = true;
    if (type === 'tor' && enabled) {
      if (!await QP.confirmTorDiscoveryRisk()) return;
      request.acknowledgeTorPrivacyRisk = true;
    }
    await QP.api('/api/discovery', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(request)});
  } catch (error) { QP.toast(error.message, 'error'); }
  finally {
    discoveryChanges.delete(type);
    if (toggle) toggle.disabled = false;
    refreshDashboard();
  }
}
function renderHomeServiceControls(snapshot) {
  for (const [service, label, prefix] of [['wan', 'WAN', 'homeWan'], ['tor', 'Tor', 'homeTor']]) {
    const state = snapshot?.[service];
    const enabled = !!(state?.desiredEnabled ?? state?.isStarted ?? service === 'wan');
    const busy = networkServiceChanges.has(service);
    const target = busy ? networkServiceChanges.get(service) : enabled;
    const button = byId(prefix + 'ToggleBtn');
    if (button) {
      button.disabled = !snapshot || busy;
      button.textContent = busy ? `${target ? 'Activando' : 'Desactivando'} ${label}…` : `${enabled ? 'Desactivar' : 'Activar'} ${label}`;
      button.setAttribute('aria-pressed', String(enabled));
    }
    const ready = !!state?.isStarted && enabled && !busy;
    const copy = byId(service === 'wan' ? 'copyWanInline' : 'copyTorInline');
    if (copy) copy.disabled = !ready || !snapshot?.node?.[service + 'Token'];
    const discovery = byId(service === 'wan' ? 'discoveryToggle' : 'torDiscoveryToggle');
    if (discovery) discovery.disabled = !snapshot || busy || discoveryChanges.has(service) || (!discovery.checked && !state?.isStarted && !enabled);
    if (service === 'tor') byId('torNewNymBtn').disabled = !ready;
    // Lo que depende de esta conexión se apaga a la vista mientras está desconectada; activándose no cuenta.
    const off = snapshot && !busy && !enabled && !state?.isStarted;
    const blocked = off ? (service === 'tor' ? 'Tor está desactivado' : 'La conexión directa está desactivada') : '';
    const activate = `Actívalo en Ajustes → Conexión y Tor${service === 'tor' ? '' : ' (modo WAN)'} para usar esta opción.`;
    // Un descubrimiento que sigue marcado se puede desmarcar, así que no se apaga.
    const wanted = !!snapshot?.discovery?.[service]?.desiredEnabled;
    QP.setUnavailable(discovery?.closest('.set-row'), wanted ? '' : blocked, activate);
    for (const control of [copy, service === 'tor' ? byId('torNewNymBtn') : null])
      QP.setUnavailable(control?.closest('.set-row'), blocked, activate);
    let detail = !snapshot ? 'Consultando…' : busy ? (target ? 'Activando…' : 'Desactivando…')
      : state?.isStarted ? (enabled ? 'Activo' : 'Deteniéndose…')
      : enabled ? (state?.lastError ? 'No se pudo iniciar' : 'Iniciando…') : 'Inactivo';
    if (!busy && enabled && !state?.isStarted && !state?.lastError && service === 'tor' && state?.bootstrapProgress > 0)
      detail = `Iniciando · ${state.bootstrapProgress}%`;
    QP.setText(prefix + 'ServiceStatus', detail);
    const status = byId(prefix + 'ServiceStatus');
    if (status) {
      status.title = enabled ? (state?.lastError || '') : '';
      status.dataset.state = busy ? 'pending' : enabled && state?.lastError && !state?.isStarted ? 'error' :
        state?.isStarted && enabled ? 'active' : enabled || state?.isStarted ? 'pending' : 'inactive';
    }
  }
}

async function setNetworkService(service, enabled) {
  if (networkServiceChanges.has(service)) return;
  networkServiceChanges.set(service, enabled);
  renderHomeServiceControls(dashboardStatus);
  try {
    await QP.api(`/api/${service}-${enabled ? 'start' : 'stop'}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' });
    QP.toast(service === 'wan' ? (enabled ? 'Conexión directa activada' : 'Conexión directa detenida') : (enabled ? 'Tor activado' : 'Tor detenido'));
  } catch (error) { QP.toast(error.message, 'error'); }
  finally {
    await refreshDashboard();
    networkServiceChanges.delete(service);
    renderHomeServiceControls(dashboardStatus);
  }
}
async function setWan(enabled) { await setNetworkService('wan', enabled); }
async function setTor(enabled) { await setNetworkService('tor', enabled); }
async function newTorCircuits(){try{await QP.api('/api/tor-newnym',{method:'POST',headers:{'Content-Type':'application/json'},body:'{}'});QP.toast('Se han solicitado nuevos circuitos Tor');}catch(e){QP.toast(e.message, 'error');}}
async function applyListenerPort() {
  if (listenerPortBusy) return;
  const input = byId('listenerPortInput'), button = byId('applyPortBtn'), feedback = byId('listenerPortFeedback');
  const port = Number(input.value);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    input.setAttribute('aria-invalid', 'true');
    feedback.textContent = 'Introduce un puerto entero entre 1 y 65535.';
    input.focus(); return;
  }
  listenerPortBusy = true; input.readOnly = true; button.disabled = true; byId('discardPortBtn').disabled = true;
  button.textContent = 'Aplicando…'; feedback.textContent = 'Aplicando el puerto de escucha…';
  input.removeAttribute('aria-invalid');
  try {
    const result = await QP.api('/api/change-listener-port', {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({port})});
    input.value = String(result.port ?? port);
    listenerPortDirty = false;
    if (dashboardStatus?.node) dashboardStatus.node.listenerPort = result.port ?? port;
    feedback.textContent = `Puerto de escucha cambiado a ${result.port ?? port}.`;
    byId('discardPortBtn').hidden = true;
  } catch (error) {
    listenerPortDirty = true;
    feedback.textContent = `No se pudo aplicar el puerto: ${error.message}. Puedes corregirlo o volver a intentarlo.`;
    byId('discardPortBtn').hidden = false;
  } finally {
    listenerPortBusy = false; input.readOnly = false; button.disabled = false; byId('discardPortBtn').disabled = false;
    button.textContent = 'Aplicar';
  }
  refreshDashboard();
}

async function connectToken() {
  const origin = QP.contactInvitationOrigin?.();
  const input = byId('tokenInput');
  const button = byId('connectTokenBtn');
  const paste = byId('pasteClipboardBtn');
  if (button.disabled) return;
  const token = input.value.trim();
  if (!token) {
    QP.setText('connectFeedback', 'Pega una invitación para continuar.');
    input.setAttribute('aria-invalid', 'true'); input.focus(); return;
  }
  input.removeAttribute('aria-invalid');
  if (QP.pools?.isInvitation(token)) {
    try { if (await QP.pools.join(token)) { input.value = ''; QP.setText('connectFeedback', 'Ya estás en el pool. Lo tienes en Ajustes, Privacidad.'); } }
    catch (error) { QP.setText('connectFeedback', error.message); input.setAttribute('aria-invalid', 'true'); }
    return;
  }
  byId('activateTokenTransport').hidden = true;
  tokenInputRevision++;
  button.disabled = true;
  input.readOnly = true;
  if (paste) paste.disabled = true;
  button.textContent = 'Buscando…';
  byId('reviewInvitation').hidden = true;
  QP.setText('connectFeedback', 'Buscando al contacto. Esperando una respuesta autenticada…');
  try {
    const result = await QP.api('/api/connect-token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ token })
    });
    if (!result.certHash) throw new Error('No se confirmó la identidad del contacto. Vuelve a intentarlo.');
    input.value = '';
    const message = result.isTrusted ? 'Contacto encontrado. Ya es de confianza.' : 'Contacto encontrado. Revisa su identidad en Inicio antes de confiar.';
    QP.setText('connectFeedback', message);
    const review = byId('reviewInvitation');
    review.hidden = !!result.isTrusted;
    review.onclick = async () => {
      try {
        const snapshot = await QP.getStatus(true);
        const peer = [...(snapshot.peers || []), ...(snapshot.verifiedContacts || [])]
          .find(p => p.certHash === result.certHash && p.identityVerified !== false);
        if (!peer || peer.isTrusted) {
          QP.setText('connectFeedback', peer ? 'Ya confías en este contacto.' : 'No se encontró la identidad para revisarla.');
          return;
        }
        QP.reviewContact(peer);
      } catch (error) { QP.setText('connectFeedback', error.message); }
    };
    QP.emit('contact_invitation_accepted', origin);
    QP.toast(message);
  } catch (e) {
    QP.setText('connectFeedback', e.message);
    const required = e.details?.requiredTransport;
    if (required === 'tor' || required === 'wan') {
      const activate = byId('activateTokenTransport'); activate.hidden = false; activate.dataset.mode = required;
      activate.textContent = required === 'tor' ? 'Activar Solo Tor y conectar' : 'Cambiar a WAN y conectar';
    } else input.setAttribute('aria-invalid', 'true');
  } finally {
    button.disabled = false;
    input.readOnly = false;
    if (paste) paste.disabled = false;
    button.textContent = input.value ? 'Reintentar búsqueda' : 'Buscar contacto';
  }
  refreshDashboard();
}

// La invitación que hay dentro de un texto copiado o de un QR, o null.
function findInvitation(text) {
  const raw = String(text || '').trim();
  const link = raw.match(/(?:qp|qphp):\/\/[^\s"'<>]+/i);
  if (link) return link[0];
  if (/^qlan1\.(?:[A-Za-z0-9+/]{51}=|[A-Za-z0-9+/]{67}=)$/.test(raw)) return raw;
  return raw.toLowerCase().includes('.onion') || /^[A-Za-z0-9+/=_-]{30,}$/.test(raw) ? raw : null;
}

async function detectClipboardToken(explicit = false) {
  if (byId('tokenInput')?.readOnly) return;
  if (!navigator.clipboard || typeof navigator.clipboard.readText !== 'function') {
    if (explicit) QP.toast('El navegador no permite acceso directo al portapapeles.', 'warn');
    return;
  }

  const revision = ++tokenInputRevision;
  try {
    const rawText = (await navigator.clipboard.readText() || '').trim();
    // A later edit, connection or paste request owns the field now, even if
    // that connection has already finished and removed its readonly state.
    if (revision !== tokenInputRevision || byId('tokenInput')?.readOnly) return;
    if (!rawText) {
      if (explicit && !await QP.invitationCodes.pasteImage()) QP.toast('El portapapeles está vacío.', 'info');
      return;
    }

    const candidate = findInvitation(rawText);

    if (candidate) {
      const input = byId('tokenInput');
      if (input && !input.readOnly) {
        if (input.value.trim() !== candidate) {
          input.value = candidate;
          input.dispatchEvent(new Event('input', {bubbles:true}));
          QP.toast('Token de conexión detectado en portapapeles y cargado.', 'info');
        } else if (explicit) {
          QP.toast('El token ya está cargado en el campo.', 'info');
        }
      }
    } else if (explicit) {
      QP.toast('No se encontró un token QP válido en el portapapeles.', 'warn');
    }
  } catch (err) {
    if (explicit && revision === tokenInputRevision) {
      QP.toast('No se pudo acceder al portapapeles: ' + (err.message || 'Permiso denegado'), 'warn');
    }
  }
}
async function respondPetition(item, accept, remember = 'once') {
  try {
    await QP.api('/api/respond-petition', {method: 'POST', headers: {'Content-Type': 'application/json'},
      body: JSON.stringify({requestId: item.requestId, accept, remember})});
    const key = item.capability === 'vpn' ? 'vpn' : normalizeProtocolName(item.protocolName);
    const app = accept && APP_DEFS.find(entry => entry.key === key);
    if (app?.href) setTimeout(() => QP.navigate(key, key === 'virtual-disk' ? `${app.href}?shareWith=${encodeURIComponent(item.peerId)}`
      : key === 'chat' ? `${app.href}?peer=${encodeURIComponent(item.peerId)}` : app.href), 120);
  } catch (error) { QP.toast(error.message, 'error'); }
  refreshDashboard();
}

function openStunModal() {
  if (!currentStunData.exactMappings || !currentStunData.exactMappings.length) {
    QP.toast('Todavía no hay respuestas STUN disponibles');
    return;
  }
  renderStunModalList();
  QP.setText('stunCopyStatus', '');
  byId('stunModal').showModal();
}

function closeStunModal() {
  byId('stunModal').close();
}

function renderStunModalList() {
  const endpoints = currentStunData.exactMappings;
  const listBody = byId('stunModalList');
  const statsBox = byId('stunModalStats');
  const focusLabel = listBody.contains(document.activeElement) ? document.activeElement.getAttribute('aria-label') : null;
  const scroll = listBody.scrollTop;
  byId('copyAllStunBtn').disabled = !endpoints.length;
  QP.clear(listBody);
  QP.clear(statsBox);

  const uniqueIps = [...new Set(endpoints.map(e => e.address).filter(Boolean))];
  const ports = [...new Set(endpoints.map(e => Number(e.port)).filter(p => !isNaN(p) && p > 0))].sort((a, b) => a - b);
  const totalHits = endpoints.reduce((sum, e) => sum + e.hits, 0);

  const stats = [
    ['Respuestas', totalHits], ['Extremos únicos', endpoints.length], ['IP únicas', uniqueIps.length],
    ['Puertos', QP.formatPorts(ports.length ? ports : currentStunData.ports, currentStunData.portMode)]
  ];
  for (const [label, value] of stats) {
    const stat = QP.el('div', '');
    stat.append(QP.el('dt', '', label), QP.el('dd', '', String(value)));
    statsBox.append(stat);
  }

  if (!endpoints.length) {
    listBody.append(QP.el('li', 'diagnostics-empty', 'Todavía no hay mapeos STUN.'));
    return;
  }

  endpoints.forEach(item => {
    const row = QP.el('li', '');
    const copy = QP.button('Copiar', 'ghost sm', () => copyStunText(item.endpoint));
    copy.setAttribute('aria-label', 'Copiar ' + item.endpoint);
    row.append(QP.el('code', '', item.endpoint), QP.el('span', 'stun-response-count', stunResponseCount(item.hits)), copy);
    listBody.append(row);
  });
  listBody.scrollTop = scroll;
  if (focusLabel) {
    const target = [...listBody.querySelectorAll('button')].find(button => button.getAttribute('aria-label') === focusLabel);
    (target || byId('closeStunModalBtn')).focus({preventScroll: true});
  }
}

function copyAllStunMappings() {
  const endpoints = currentStunData.exactMappings.map(item => item.endpoint);
  if (endpoints.length) return copyStunText(endpoints.join('\n'));
}

async function copyStunText(text) {
  const success = await QP.copy(text, {notify: false});
  QP.setText('stunCopyStatus', success ? 'Copiado al portapapeles.' : 'No se pudo copiar. Puedes seleccionar la dirección y copiarla manualmente.');
}

function renderQuicMobility(m) {
  const box = byId('quicMobility');
  if (!box || !m) return;
  const states = {
    changing: 'Cambiando de red', preparing: 'Preparando otra conexión', recovering: 'Reconectando',
    recovered: 'Sesión recuperada', migration: 'Nueva ruta confirmada', replacement: 'Relevo confirmado',
    rebinding: 'Cambio de dirección detectado', retained: 'La ruta anterior sigue respondiendo',
    uncertain: 'Relevo sin confirmar. Se ha cerrado la conexión anterior.',
    'replacement-failed': 'No se pudo completar el relevo', 'path-unverified': 'No se pudo verificar la ruta'
  };
  const last = [...(m.recent || [])].reverse().find(e => Object.hasOwn(states, e.state));
  box.hidden = !m.authenticated && !last;
  QP.setText('quicPathState', last ? states[last.state] : 'Conexión directa autenticada');
  QP.setText('quicSecurityState', m.authenticated
    ? 'X25519MLKEM768 · Firma ML-DSA-65 verificada · Identidad vinculada a TLS'
    : 'Sin conexiones directas autenticadas');
  const ms = n => Number.isFinite(n) ? n.toLocaleString('es-ES') + ' ms' : 'sin muestras';
  QP.setText('quicPathTimes', 'Duración de los cambios completados · p50 ' + ms(m.p50Ms) + ' · p95 ' + ms(m.p95Ms));
  const memory = Number.isFinite(m.peakBytes) ? (m.peakBytes / 1048576).toLocaleString('es-ES', { maximumFractionDigits: 2 }) + ' MiB' : 'sin muestras';
  QP.setText('quicBufferState', 'Pico de buffers · ' + memory + ' · Datagramas caducados ' + (m.expiredDatagrams ?? '—') + ' · Descartes por cola ' + (m.overflowDatagrams ?? '—'));
  const missed = (m.settings || []).filter(f => !(f.satisfied ?? f.Satisfied)).map(f => f.field ?? f.Field);
  QP.setText('quicSettingState', missed.length ? 'Ajustes sin confirmar · ' + missed.join(', ') : '');
}

function renderQuicTelemetry(s) {
  const body = byId('quicTelemetryBody');
  if (!body || !s) return;

  const telemetry = window.NetworkTelemetry;
  renderQuicMobility(s.mobility);
  const entries = Array.isArray(s) ? s : s.quicTelemetry ?? s.sessions;
  const sessions = telemetry.unique(Array.isArray(entries) ? entries : (s.peers || []).filter(p => p.telemetry).map(p => ({
    peerId: p.id || p.peerId,
    peerName: p.name || p.peerName,
    protocolName: 'QUIC directo',
    transportType: p.isTor ? 'Tor' : (p.activeTransport || 'WAN'),
    telemetry: p.telemetry
  })));
  telemetry.update(sessions);

  const count = sessions.length;
  const badge = byId('quicTelemetryStatusBadge');
  const label = `${count} ${count === 1 ? 'conexión activa' : 'conexiones activas'}`;
  if (badge.textContent !== label) badge.replaceChildren(QP.el('span', `status-dot ${count ? 'on' : ''}`), label);
  byId('quicSessionsEmpty').hidden = count > 0;

  const focused = body.contains(document.activeElement) ? document.activeElement : null;
  const current = new Map([...body.children].map(row => [row.dataset.connectionKey, row]));
  for (const [index, item] of sessions.entries()) {
    const key = telemetry.identity(item);
    const row = current.get(key) || byId('quicSessionTemplate').content.firstElementChild.cloneNode(true);
    current.delete(key);
    row.dataset.connectionKey = key;
    updateQuicSession(row, item);
    if (body.children[index] !== row) body.insertBefore(row, body.children[index] || null);
  }
  for (const row of current.values()) row.remove();
  if (focused?.isConnected && document.activeElement !== focused) focused.focus({preventScroll: true});
}

function updateQuicSession(row, item) {
  const t = item.telemetry || {};
  const measured = (value, unit) => value == null ? '—' : `${diagnosticNumber.format(value)}${unit}`;
  const bytes = value => value == null ? '—' : QP.fmtBytes(value).replace('.', ',');
  const transport = /^wan$/i.test(item.transportType) ? 'WAN' : item.transportType || '—';
  const ecn = t.ecnCapable ? 'Activo' : t.ecnEnabled ? 'Configurado' : 'Inactivo';
  const ecnEvents = t.sendEcnCongestionCount;
  const values = {
    name: item.peerName || 'Contacto',
    id: QP.canonicalId(item.peerId) || '—',
    transport,
    protocol: item.protocolName || 'Protocolo desconocido',
    rtt: measured(t.rttMs, ' ms'),
    minRtt: measured(t.minRttMs, ' ms'),
    maxRtt: measured(t.maxRttMs, ' ms'),
    rttVariance: measured(t.rttVarianceMs, ' ms'),
    loss: measured(t.packetLossPercentage, ' %'),
    lost: t.sendSuspectedLostPackets ?? '—',
    retransmittable: t.sendRetransmittablePackets ?? '—',
    cwnd: bytes(t.sendCongestionWindow),
    mtu: 'MTU ' + measured(t.pathMtu, ' B'),
    tx: 'Tx ' + bytes(t.sendTotalBytes),
    rx: 'Rx ' + bytes(t.recvTotalBytes),
    endpoint: t.nativeRemoteEndpoint || '—',
    cipher: t.cipherSuite || '—',
    alpn: t.alpn || '—',
    handshake: measured(t.handshakeDurationMs, ' ms'),
    sent: t.sendTotalPackets ?? '—',
    received: t.recvTotalPackets ?? '—',
    dropped: t.recvDroppedPackets ?? '—',
    duplicate: t.recvDuplicatePackets ?? '—',
    ecn: t.ecnEnabled != null || t.ecnCapable != null
      ? `${ecn} · ${ecnEvents ?? '—'} ${ecnEvents === 1 ? 'evento' : 'eventos'}`
      : '—'
  };
  for (const field of row.querySelectorAll('[data-field]')) {
    const value = String(values[field.dataset.field]);
    if (field.textContent !== value) field.textContent = value;
  }
  row.querySelector('[data-field="transport"]').dataset.transport = transport.toLowerCase();
  row.querySelector('[data-field="loss"]').classList.toggle('quic-loss-high', t.packetLossPercentage > 1);
  row.querySelector('[data-quic-xdp]').hidden = !t.xdpRequested;
}
