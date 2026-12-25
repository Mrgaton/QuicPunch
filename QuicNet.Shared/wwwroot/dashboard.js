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
  byId('savedPeersBody').addEventListener('click', event => {
    const copy = event.target.closest('[data-copy]');
    if (copy) void QP.copy(copy.dataset.copy);
  });
  byId('copyWanInline').addEventListener('click', () => copyConnectionCode('wan'));
  byId('copyTorInline').addEventListener('click', () => copyConnectionCode('tor'));
  for (const button of document.querySelectorAll('[data-connection-code]')) {
    button.addEventListener('click', () => openConnectionCode(button.dataset.connectionCode));
  }
  for (const row of document.querySelectorAll('[data-invitation]')) {
    const field = row.querySelector('input');
    const label = row.dataset.invitation === 'wan' ? 'WAN' : 'Tor';
    field.addEventListener('focus', () => field.select());
    row.querySelector('button').addEventListener('click', async () => {
      if (!field.value) return;
      const copied = await QP.copy(field.value, {notify:false});
      if (!copied) { field.focus(); field.select(); }
      QP.setText('ownCodeFeedback', copied ? `Invitación ${label} copiada.` : 'Código seleccionado. Cópialo manualmente.');
    });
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
  byId('connectAllDiscoveredBtn')?.addEventListener('click', connectAllDiscovered);
  byId('saveAllBtn').addEventListener('click', saveAllPeers);
  byId('discoveryToggle').addEventListener('change', e => setDiscovery(e.target.checked, 'wan'));
  byId('torDiscoveryToggle')?.addEventListener('change', e => setDiscovery(e.target.checked, 'tor'));
  const filterSaved = () => {
    savedLimit = 30;
    if (QP.state.status) renderSavedDirectory(QP.state.status);
  };
  byId('savedContactSearch')?.addEventListener('input',filterSaved);
  byId('savedContactNetwork')?.addEventListener('change',filterSaved);
  byId('moreSavedContacts')?.addEventListener('click',() => {
    const start = savedLimit;
    savedLimit += 30;
    if (QP.state.status) renderSavedDirectory(QP.state.status);
    byId('savedPeersBody').children[start]?.querySelector('.identity-mark')?.focus();
  });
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
  byId('clearOfflineSavedBtn')?.addEventListener('click', clearOfflineSavedPeers);
  byId('addSavedPeerBtn').addEventListener('click', () => openSavedPeerEditor());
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
async function copyConnectionCode(service) {
  const token = fullToken(dashboardStatus?.node?.[service + 'Token']);
  if (!token || await QP.copy(token)) return;
  openConnectionCode(service);
  const code = byId(service + 'TokenBox');
  code.focus();
  const range = document.createRange(); range.selectNodeContents(code);
  const selection = window.getSelection(); selection.removeAllRanges(); selection.addRange(range);
}
function openConnectionCode(service) {
  byId('connectionCodeTitle').textContent = service === 'wan' ? 'Código de invitación WAN' : 'Código de invitación Tor';
  byId('wanTokenBox').hidden = service !== 'wan';
  byId('torTokenBox').hidden = service !== 'tor';
  const dialog = byId('connectionCodeDialog');
  if (!dialog.open) dialog.showModal();
}
function td(text, className = '') { const node = document.createElement('td'); if (className) node.className = className; node.textContent = text ?? ''; return node; }
function emptyRow(body, cols, text) { const tr = document.createElement('tr'); const cell = td(text, 'empty-cell'); cell.colSpan = cols; tr.appendChild(cell); body.appendChild(tr); }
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
  const inMode = peer => QP.peerInConnectionMode(peer, s);
  const peers = (s.peers || []).filter(inMode);
  const isResponsive = p => p.isQuicConnected || (Number(p.unresponsiveSeconds ?? p.lastSeenSecondsAgo ?? 99999) < 60);
  const connected = peers.filter(p => p.isQuicConnected);
  const available = peers.filter(p => p.isTrusted && !p.isQuicConnected && isResponsive(p));
  const reviewed = new Set(s.preferences?.ReviewedUntrustedPeers || []);
  const untrusted = [...peers, ...(s.verifiedContacts || []).filter(inMode).map(p=>({...p, offline:true}))]
    .filter(p => !p.isTrusted && p.identityVerified !== false && p.certHash && !reviewed.has(p.certHash));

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
  for (const [service, label] of [['wan', 'WAN'], ['tor', 'Tor']]) {
    const text = fullToken(s.node?.[service + 'Token']) || (s[service]?.isStarted === false ? `Servicio ${label} inactivo` : `Preparando invitación ${label}…`);
    const row = document.querySelector(`[data-invitation="${service}"]`);
    const field = row.querySelector('input');
    const active = s[service]?.isStarted ?? s[service]?.running;
    const invitation = active === false ? '' : fullToken(s.node?.[service + 'Token']);
    if (field.value !== invitation) {
      field.value = invitation;
      QP.setText('ownCodeFeedback', '');
    }
    field.placeholder = active === false ? 'Servicio inactivo' : 'Preparando código…';
    row.querySelector('button').disabled = !invitation;
    const code = byId(service + 'TokenBox');
    // Preserve manual text selection across periodic status updates.
    if (code.textContent !== text) code.textContent = text;
  }
  renderHomeServiceControls(s);
  byId('discoveryToggle').checked = !!(s.discovery?.wan?.desiredEnabled ?? s.discovery?.desiredEnabled);
  byId('discoveryToggle').disabled = networkServiceChanges.has('wan') || discoveryChanges.has('wan') || (!byId('discoveryToggle').checked && s.wan?.isStarted === false && !s.wan?.desiredEnabled);
  if (byId('torDiscoveryToggle')) {
    byId('torDiscoveryToggle').checked = !!s.discovery?.tor?.desiredEnabled;
    byId('torDiscoveryToggle').disabled = networkServiceChanges.has('tor') || discoveryChanges.has('tor') || (!byId('torDiscoveryToggle').checked && s.tor?.isStarted === false && !s.tor?.desiredEnabled);
  }

  renderStun(s.stun || {}, s.node || {});

  renderDiscovered((s.discoveredPeers || []).filter(inMode), s);
  renderInterrogations((s.activeInterrogations || []).filter(inMode));
  renderConnected(connected, s);
  renderAvailable(available);
  renderUntrusted(untrusted);
  renderUntrustedAttention(untrusted);
  renderSavedDirectory(s);
  renderActiveApps(s);
  renderQuicTelemetry(s);
  renderRequests(s.pendingPetitions || [], s);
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

function renderDiscovered(items, s) {
  const body = byId('discoveredPeersBody');
  if (!body) return;
  QP.clear(body);
  if (!items.length) {
    const isDiscoveryOn = !!s.discovery?.desiredEnabled || !!s.discovery?.running;
    emptyRow(body, 6, isDiscoveryOn ? 'Todavía no se han descubierto contactos. Aparecerán aquí cuando estén disponibles.' : 'El descubrimiento está detenido. Puedes activarlo en los ajustes de conexión.');
    return;
  }

  items.forEach(item => {
    const tr = document.createElement('tr');

    const pcell = document.createElement('td');
    const name = QP.el('div', 'peer-primary', item.name || 'Discovered Peer');
    const tags = QP.el('div', 'peer-inline-tags');
    tags.appendChild(QP.el('span', 'badge blue', item.source || 'Nostr'));
    if (item.isTor) tags.appendChild(QP.el('span', 'badge purple', 'Tor'));
    else tags.appendChild(QP.el('span', 'badge green', 'WAN'));
    if (item.isCertVerified) {
      const verifiedBadge = QP.el('span', 'badge green', 'Identidad verificada');
      verifiedBadge.title = 'Cryptographically verified: The Nostr announcement carries the certificate public key, matching the token hash and validating the token signature.';
      tags.appendChild(verifiedBadge);
    }
    if (item.isSaved) tags.appendChild(QP.el('span', 'badge green', 'Contacto guardado'));
    if (item.isSaved && item.endpointChanged) tags.appendChild(QP.el('span', 'badge yellow', 'Nueva dirección'));
    
    pcell.append(name);
    if (item.isSaved && item.discoveredName && item.discoveredName !== item.name) {
      pcell.append(QP.el('div', 'peer-sub', `Discovered as "${item.discoveredName}"`));
    }
    pcell.append(QP.el('div', 'peer-sub mono', item.canonicalId || QP.canonicalId(item.certHash || item.id)), tags);
    tr.appendChild(pcell);

    const typeCell = document.createElement('td');
    typeCell.appendChild(QP.el('div', 'mono', item.networkType || 'Wan'));
    typeCell.appendChild(QP.el('div', 'peer-sub', item.source || 'Nostr'));
    tr.appendChild(typeCell);

    const addrCell = document.createElement('td');
    addrCell.className = 'mono wrap';
    if (item.isTor && item.onionAddress) {
      addrCell.appendChild(QP.el('div', 'mono', item.onionAddress));
    } else if ((item.addresses || []).length) {
      addrCell.appendChild(QP.el('div', 'mono wrap', item.addresses.join(', ')));
    } else {
      addrCell.appendChild(QP.el('div', 'muted', 'Token endpoint'));
    }
    tr.appendChild(addrCell);

    tr.appendChild(td(formatPeerPorts(item), 'mono'));

    const timeCell = document.createElement('td');
    const secAgo = Number(item.lastSeenSecondsAgo || 0);
    const timeStr = secAgo < 60 ? `Hace ${secAgo} s` : `Hace ${Math.floor(secAgo / 60)} min`;
    timeCell.appendChild(QP.el('div', '', timeStr));
    timeCell.appendChild(QP.el('div', 'peer-sub', item.discoveredAt || ''));
    tr.appendChild(timeCell);

    const actionsCell = document.createElement('td');
    const actions = QP.el('div', 'mini-actions');
    actions.append(
      QP.button('Conectar', 'accent', () => connectDiscoveredPeer(item))
    );
    actions.append(
      QP.button('Descartar', 'ghost', () => dismissDiscoveredPeer(item.certHash))
    );
    actionsCell.appendChild(actions);
    tr.appendChild(actionsCell);

    body.appendChild(tr);
  });
}

async function connectDiscoveredPeer(item) {
  try {
    await QP.api('/api/connect-discovered-peer', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ token: item.token, certHash: item.certHash })
    });
    QP.toast(`Connecting to ${item.name || 'discovered peer'}…`);
  } catch (e) {
    QP.toast(e.message, 'error');
  }
  refreshDashboard();
}

async function dismissDiscoveredPeer(certHash) {
  try {
    await QP.api('/api/dismiss-discovered-peer', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ certHash })
    });
    QP.toast('Contacto descubierto descartado');
  } catch (e) {
    QP.toast(e.message, 'error');
  }
  refreshDashboard();
}

async function connectAllDiscovered() {
  try {
    const res = await QP.api('/api/connect-all-discovered', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: '{}'
    });
    QP.toast(`Connecting to ${res.count || 0} discovered peer(s)…`);
  } catch (e) {
    QP.toast(e.message, 'error');
  }
  refreshDashboard();
}

function renderInterrogations(items) {
  const body = byId('interrogationsBody'); QP.clear(body);
  if (!items.length) { emptyRow(body, 5, 'No hay conexiones en curso.'); return; }
  items.forEach(item => {
    const tr = document.createElement('tr');
    const peer = td(item.peerName || 'Contacto');
    if (item.probeRounds >= 3) peer.append(QP.el('div', 'peer-sub', 'WAN sin respuesta UDP · reintentando'));
    peer.appendChild(QP.el('div', 'peer-sub mono', item.canonicalId || QP.canonicalId(item.certHash || item.peerId || item.id)));
    tr.append(peer, td((item.addresses || []).join(', ') || 'Unknown', 'mono wrap'), td(formatPeerPorts(item), 'mono'), td(item.startTime || '—'));
    const actions = document.createElement('td'); actions.appendChild(QP.button('Cancelar', 'danger', () => cancelInterrogation(item.sessionId || item.id))); tr.appendChild(actions);
    body.appendChild(tr);
  });
}

function renderConnected(peers, s) {
  const saveAllBtn = byId('saveAllBtn');
  if (saveAllBtn) {
    const unsavedCount = (peers || []).filter(p => !p.isSaved).length;
    saveAllBtn.disabled = unsavedCount === 0;
    saveAllBtn.title = unsavedCount > 0 ? `Guardar ${unsavedCount} peer(s) no guardado(s)` : 'Todos los peers conectados ya están guardados';
  }

  const body = byId('connectedPeers'); QP.clear(body);
  if (!peers.length) { emptyRow(body, 6, 'No hay conexiones QUIC establecidas.'); return; }
  peers.forEach(peer => {
    const tr = document.createElement('tr');
    const pcell = document.createElement('td');
    const name = QP.el('div', 'peer-primary', peer.name || 'Peer');
    const tags = QP.el('div', 'peer-inline-tags');
    if (peer.isQuicConnected) tags.appendChild(QP.el('span', 'badge purple', 'QUIC'));
    if (peer.isSaved) tags.appendChild(QP.el('span', 'badge green', 'Guardado'));
    if (peer.hasCipher) tags.appendChild(QP.el('span', 'badge green', 'Cifrado'));
    pcell.append(name, QP.el('div', 'peer-sub mono', peer.canonicalId || QP.canonicalId(peer.certHash || peer.id)), tags);
    tr.appendChild(pcell);

    const transport = document.createElement('td');
    const transportName = peer.isTor || peer.activeTransport?.toLowerCase() === 'tor' ? 'Tor' : 'WAN';
    transport.append(QP.el('div', '', transportName), QP.el('div', 'peer-sub mono', peer.quicEndpoint || peer.activeEndPoint || QP.peerMeta(peer)));
    if (peer.telemetry?.congestionAlgorithm) {
      const isBbr = String(peer.telemetry.congestionAlgorithm).toUpperCase() === 'BBR';
      transport.appendChild(QP.el('span', `badge ${isBbr ? 'badge-cc-bbr' : 'badge-cc-cubic'} space-top-xs`, peer.telemetry.congestionAlgorithm));
    }
    tr.appendChild(transport);

    const pingCell = document.createElement('td');
    const unresponsive = Number(peer.unresponsiveSeconds ?? peer.lastSeenSecondsAgo ?? 99999);
    const pingVal = peer.telemetry?.rttMs ?? (peer.ping !== null && peer.ping !== undefined ? Number(peer.ping) : null);
    if (peer.isQuicConnected) {
      const pingBadge = QP.el('span', 'badge green', pingVal !== null && !isNaN(pingVal) ? `${pingVal} ms` : '—');
      pingBadge.title = 'Native QUIC smoothed RTT (MsQuic statistics)';
      pingCell.appendChild(pingBadge);
      const sub = QP.el('div', 'peer-sub text-muted', 'QUIC RTT');
      if (peer.telemetry?.packetLossPercentage !== undefined && peer.telemetry.packetLossPercentage > 0) {
        sub.textContent = `QUIC · Loss: ${peer.telemetry.packetLossPercentage}%`;
        sub.className = 'peer-sub text-warn';
      }
      pingCell.appendChild(sub);
    } else if (unresponsive > 10) {
      pingCell.appendChild(QP.el('span', 'badge red', `Sin respuesta (${QP.formatDuration(unresponsive)})`));
    } else if (pingVal !== null && !isNaN(pingVal)) {
      pingCell.appendChild(QP.el('span', 'badge green', `${pingVal} ms`));
      if (peer.telemetry?.packetLossPercentage !== undefined && peer.telemetry.packetLossPercentage > 0) {
        pingCell.appendChild(QP.el('div', 'peer-sub text-warn', `Loss: ${peer.telemetry.packetLossPercentage}%`));
      }
    } else if (unresponsive <= 10) {
      pingCell.appendChild(QP.el('span', 'badge green', '< 1 ms'));
    } else {
      pingCell.textContent = '—';
    }
    tr.appendChild(pingCell);

    const sessions = sessionLabels(peer.id, s);
    const sessionCell = document.createElement('td');
    if (sessions.length) sessions.forEach(label => sessionCell.appendChild(QP.el('span', 'badge blue session-badge', label)));
    else sessionCell.appendChild(QP.el('span', 'muted', peer.isQuicConnected ? 'Conexión lista' : 'Sin sesiones de aplicación'));
    tr.appendChild(sessionCell);

    const trustCell = document.createElement('td');
    const trustActions = QP.el('div', 'mini-actions');
    if (!peer.isQuicConnected) {
      trustActions.appendChild(QP.button('Conectar', 'accent', () => connectPeerDirect(peer.id)));
    }
    trustActions.append(
      QP.button(peer.isSaved ? 'No guardar' : 'Guardar', peer.isSaved ? '' : 'green', () => savePeer(peer.id, !peer.isSaved))
    );
    if (!peer.isSaved) trustActions.appendChild(QP.button('Retirar confianza', 'ghost', () => trustPeer(peer.id, false)));
    trustCell.appendChild(trustActions); tr.appendChild(trustCell);

    const finalCell = document.createElement('td'); finalCell.appendChild(QP.button('Desconectar', 'ghost', () => disconnectPeer(peer.id))); tr.appendChild(finalCell);
    body.appendChild(tr);
  });
}

function renderAvailable(peers) {
  const body = byId('availablePeers'); QP.clear(body);
  if (!peers.length) { emptyRow(body, 4, 'No hay contactos disponibles pendientes de conexión.'); return; }
  peers.forEach(peer => {
    const tr = document.createElement('tr');
    const name = td(peer.name || 'Peer');
    name.appendChild(QP.el('div', 'peer-sub mono', peer.canonicalId || QP.canonicalId(peer.certHash || peer.id)));
    const connecting = peer.connectionState === 'connecting';
    const actions = document.createElement('td');
    const connect = QP.button(connecting ? 'Conectando…' : 'Conectar QUIC', 'accent', () => connectPeerDirect(peer.id));
    connect.disabled = connecting;
    actions.append(connect, QP.button(peer.isSaved ? 'No guardar' : 'Guardar', '', () => savePeer(peer.id, !peer.isSaved)));
    tr.append(name, td(peer.endpoint || QP.peerMeta(peer), 'mono wrap'), td(connecting ? 'Negociando QUIC' : 'Disponible por señalización · QUIC sin conectar'), actions);
    body.appendChild(tr);
  });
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

function sessionLabels(peerId, s) {
  const labels = [];
  if ((s.activeChats || []).some(x => x.peerId === peerId)) labels.push('Chat');
  if ((s.activeVoiceCalls || []).some(x => x.peerId === peerId)) labels.push('Voice');
  return labels;
}

function renderUntrusted(peers) {
  const body = byId('untrustedPeers'); QP.clear(body);
  if (!peers.length) { emptyRow(body, 6, 'No hay contactos pendientes de revisión.'); return; }
  peers.forEach(peer => {
    const tr = document.createElement('tr');
    const p = td(peer.name || 'Contacto');
    p.appendChild(QP.el('div', 'peer-sub', peer.offline ? 'Sin conexión' : peer.isQuicConnected
      ? 'QUIC conectado · aplicaciones bloqueadas' : peer.connectionState === 'connecting' ? 'Conectando…' : 'Disponible'));
    tr.appendChild(p);
    tr.append(td(peer.isTor ? 'Tor' : (peer.activeTransport || peer.networkType || 'WAN')), td(peer.quicEndpoint || peer.activeEndPoint || QP.peerMeta(peer), 'mono wrap'), td(peer.offline ? '—' : peer.lastSeenFormatted || `Hace ${peer.lastSeenSecondsAgo || 0} s`), td(peer.canonicalId || (peer.certHash ? QP.canonicalId(peer.certHash) : '—'), 'mono'));
    const actions = document.createElement('td');
    const wrap = QP.el('div', 'mini-actions');
    wrap.append(QP.button('Revisar identidad', 'accent', () => QP.reviewContact(peer)));
    if (!peer.offline) wrap.append(QP.button('Desconectar', 'ghost', () => disconnectPeer(peer.id)));
    actions.appendChild(wrap);
    tr.appendChild(actions);
    body.appendChild(tr);
  });
}

function renderUntrustedAttention(peers) {
  const count = peers.length;
  for (const id of ['untrustedTabCount']) {
    const badge = byId(id);
    if (!badge) continue;
    badge.textContent = String(count);
    badge.classList.toggle('hidden', count === 0);
  }
  document.querySelector('[data-group="peerdir"][data-subtab="tab-untrusted-peers"]')?.classList.toggle('needs-attention', count > 0);
}

let savedLimit = 30;
function renderSavedDirectory(snapshot) {
  const network = byId('savedContactNetwork')?.value || 'all';
  const saved = (snapshot.savedPeers || []).filter(peer => network === 'all' ? QP.peerInConnectionMode(peer,snapshot) :
    (peer.isTor || peer.networkType === 'Tor' || !!peer.onionAddress) === (network === 'tor'));
  const peers = new Map((snapshot.peers || []).map(peer => [peer.certHash,peer]));
  renderSaved(saved,peers,snapshot);
}

function renderSaved(saved, peers, snapshot) {
  const body = byId('savedPeersBody');
  const fold = value => value.normalize('NFD').replace(/\p{M}/gu,'').toLocaleLowerCase('es');
  const query = fold(byId('savedContactSearch')?.value.trim() || '');
  if (query) saved = saved.filter(item => fold([item.name,item.deviceName,item.onionAddress,...(item.addresses || [])].join(' ')).includes(query));
  const total = saved.length;
  const count = byId('savedContactCount');
  count.hidden = !total || (!query && total <= 30);
  const summary = total > savedLimit ? 'Mostrando ' + savedLimit + ' de ' + total : total === 1 ? '1 contacto' : total + ' contactos';
  if (count.textContent !== summary) count.textContent = summary;
  byId('moreSavedContacts').hidden = total <= savedLimit;
  saved = saved.slice(0,savedLimit);
  byId('savedPeersEmpty').textContent = query ? 'Sin coincidencias. Prueba otro nombre o dirección.' : 'Todavía no has guardado contactos.';
  byId('savedPeersLoading').hidden = true;
  byId('contactConnectionDetails').hidden = false;
  const focused = body.contains(document.activeElement) ? document.activeElement : null;
  const previous = new Map([...body.children].map(row => [row.savedItem.certHash, row]));
  const savedHashes = new Set(saved.map(item => item.certHash));
  for (const [hash, row] of previous) {
    if (!savedHashes.has(hash)) row.remove();
  }
  byId('savedPeersEmpty').hidden = saved.length > 0;
  byId('clearOfflineSavedBtn').disabled = !snapshot.savedPeers?.length;
  saved.forEach((entry, index) => {
    const existing = previous.get(entry.certHash);
    const item = Object.assign(existing?.savedItem || {}, entry);
    const live = peers.get(item.certHash);
    const identity = {...item, ...live, name: item.name || live?.name || 'Contacto guardado'};
    const draft = createSavedContactRow(item, identity);
    if (existing) syncSavedRow(existing, draft);
    const row = existing || draft;
    QP.identity.mount(row.querySelector('.saved-contact-identity'), identity, {
      snapshot, showPresence: true, showLatency: true
    });
    if (body.children[index] !== row) body.insertBefore(row, body.children[index] || null);
  });
  if (focused?.isConnected && document.activeElement !== focused) focused.focus({preventScroll: true});
}

function createSavedContactRow(item, identity) {
  const row = QP.el('li', 'saved-contact');
  row.savedItem = item;
  const header = QP.el('div', 'saved-contact-header');
  if (item.needsNewInvitation) {
    header.append(QP.el('div', 'saved-contact-identity'), QP.el('span', 'peer-sub', 'Contacto de una versión anterior'));
    row.append(header, QP.el('p', 'saved-access-note', 'Para volver a conectar, añade a esta persona como contacto nuevo.'),
      QP.button('Eliminar', 'ghost', () => deleteSavedPeer(item)));
    return row;
  }
  const controls = QP.el('div', 'saved-contact-switches');
  const admin = item.profile === 'administrator';
  function addSwitch(label, accessibleLabel, checked, change) {
    const field = QP.el('label', 'connection-switch-row');
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.checked = checked;
    input.setAttribute('role', 'switch');
    input.setAttribute('aria-label', accessibleLabel);
    input.addEventListener('change', () => change(input));
    field.append(QP.el('span', '', label), input);
    controls.append(field);
  }
  addSwitch('Administrador', 'Administrador · ' + identity.name, admin, input => changeSavedAdministrator(item, input));
  const untrusted = item.isTrusted === false;
  controls.querySelector('input').disabled = untrusted;
  addSwitch('Conexión automática', 'Conectar automáticamente con ' + identity.name, !!item.autoConnect,
    input => toggleSavedAutoConnect(item.certHash, input.checked));
  header.append(QP.el('div', 'saved-contact-identity'), controls);

  const facts = savedConnectionFacts(item);
  const actions = QP.el('div', 'saved-contact-actions');
  actions.append(
    QP.button('Reconectar', '', () => reconnectSavedPeer(item.certHash)),
    QP.button('Editar', '', () => openSavedPeerEditor(item)),
    QP.button('Eliminar', 'ghost', () => deleteSavedPeer(item))
  );
  const footer = QP.el('div', 'saved-contact-footer');
  const connection = QP.el('details', 'saved-connection');
  connection.append(QP.el('summary','','Datos de conexión'),facts);

  const permissions = QP.el('details', 'peer-permissions');
  permissions.hidden = untrusted;
  permissions.append(QP.el('summary', '', 'Permisos automáticos'));
  const choices = QP.el('div', 'peer-permission-grid');
  const options = [
    ['chat', 'Chat directo'], ['voice', 'Llamadas'], ['speedtest', 'Prueba de velocidad'],
    ['virtual-disk', 'Disco virtual (carpetas compartidas)'],
    ['screen-share-request', 'Pedir mi pantalla'], ['screen-settings', 'Cambiar ajustes de mi transmisión']
  ];
  for (const [key, label] of options) {
    const control = QP.el('label', 'peer-permission-choice');
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.checked = admin || key === 'chat' || (item.automaticPermissions || []).includes(key);
    input.disabled = admin || key === 'chat';
    input.addEventListener('change', () => setSavedPeerPermission(item.certHash, key, input.checked));
    control.append(input, QP.el('span', '', label));
    choices.append(control);
  }
  permissions.append(QP.el('p','saved-access-note', admin
    ? 'El acceso de administrador incluye cámara y micrófono. Desactívalo para elegir los permisos por separado.'
    : 'Las acciones marcadas se aceptan sin preguntar. Para la cámara y el micrófono se pedirá permiso.'), choices);
  const trustNote = QP.el('p', 'saved-access-note', 'Guardado sin confianza. Revisa su identidad en Inicio para conceder permisos.');
  trustNote.hidden = !untrusted;
  footer.append(actions, permissions, connection);
  row.append(header, footer, trustNote);
  return row;
}

// One line per address. A long list shows the first ones and keeps the rest one click away.
function savedConnectionFacts(item) {
  const facts = QP.el('div', 'saved-contact-facts');
  const addresses = item.onionAddress ? [item.onionAddress] : item.addresses || [];
  const kind = address => address.endsWith('.onion') ? 'Tor' : address.includes(':') ? 'IPv6' : 'IPv4';
  const line = address => {
    const entry = QP.el('li'), copy = QP.button('Copiar', 'ghost');
    copy.type = 'button';
    copy.dataset.copy = address;
    copy.setAttribute('aria-label', 'Copiar ' + address);
    entry.append(QP.el('span', 'set-tag', kind(address)), QP.el('span', 'mono', address), copy);
    return entry;
  };
  const list = QP.el('ul', 'saved-addresses');
  list.setAttribute('aria-label', 'Direcciones');
  list.append(...addresses.slice(0, 4).map(line));
  facts.append(QP.el('h4', '', addresses.length === 1 ? 'Dirección' : 'Direcciones'));
  facts.append(addresses.length ? list : QP.el('p', 'saved-access-note', 'QuicNet todavía no conoce ninguna dirección de este contacto.'));
  if (addresses.length > 4) {
    const more = QP.el('details', 'disclosure'), rest = QP.el('ul', 'saved-addresses');
    rest.append(...addresses.slice(4).map(line));
    more.append(QP.el('summary', '', 'Ver ' + (addresses.length - 4) + ' más'), rest);
    facts.append(more);
  }
  if (!item.onionAddress) {
    const ports = item.portMode === 'Multiple' && item.ports?.length ? item.ports.map(String) : [formatPeerPorts(item)];
    const chips = QP.el('p', 'saved-ports');
    chips.append(...ports.map(port => QP.el('span', 'set-tag mono', port)));
    facts.append(QP.el('h4', '', ports.length === 1 ? 'Puerto UDP' : 'Puertos UDP'), chips);
  }
  return facts;
}

// Preserve the actual focused controls and open disclosures across status snapshots.
function syncSavedRow(target,source) {
  if(target.nodeType===Node.TEXT_NODE){if(target.data!==source.data)target.data=source.data;return;}
  if (target.classList.contains('saved-contact-identity')) return;
  const pending=target.dataset?.pending;
  for(const attr of [...target.attributes]) if(attr.name!=='open'&&attr.name!=='data-pending'&&!(pending&&attr.name==='aria-disabled')&&!source.hasAttribute(attr.name))target.removeAttribute(attr.name);
  for(const attr of source.attributes) if(attr.name!=='open'&&target.getAttribute(attr.name)!==attr.value)target.setAttribute(attr.name,attr.value);
  for(let i=0;i<source.childNodes.length;i++){
    const a=target.childNodes[i],b=source.childNodes[i];
    if(!a)target.appendChild(b.cloneNode(true));
    else if(a.nodeName!==b.nodeName)a.replaceWith(b.cloneNode(true));
    else syncSavedRow(a,b);
  }
  while(target.childNodes.length>source.childNodes.length)target.lastChild.remove();
  if (!pending && target.matches('input[type="checkbox"]')) target.checked = source.checked;
}

async function changeSavedAdministrator(item, input) {
  const enable = input.checked;
  input.checked = item.profile === 'administrator';
  if (input.dataset.pending) return;
  input.dataset.pending = 'true';
  input.setAttribute('aria-disabled', 'true');
  try {
    if (enable && !await QP.confirmAction({
      title: 'Conceder acceso de administrador',
      message: `«${item.name || 'Este contacto'}» podrá usar tu cámara y micrófono incluso sin una llamada, abrir sesiones de QuicNet, solicitar tu pantalla, cambiar los ajustes de la transmisión y usar el ratón y el teclado mientras compartes. También podrá explorar los discos y darse acceso a las carpetas y archivos que QuicNet pueda abrir. Estas acciones se autorizarán sin volver a pedirte permiso. Para retirar el acceso, desactiva Administrador.`,
      confirmLabel: 'Conceder acceso',
      danger: true
    })) return;
    const profile = enable ? 'administrator' : 'friend';
    await QP.api('/api/peer/profile', {method: 'POST', headers: {'Content-Type': 'application/json'},
      body: JSON.stringify({certHash: item.certHash, profile})});
    item.profile = profile;
    QP.toast(enable ? 'Acceso de administrador concedido' : 'Acceso de administrador retirado');
    await refreshDashboard();
  } catch (error) {
    QP.toast(error.message, 'error');
  } finally {
    delete input.dataset.pending;
    input.removeAttribute('aria-disabled');
    input.checked = item.profile === 'administrator';
  }
}

function renderActiveApps(s) {
  const body = byId('activeAppsBody'); QP.clear(body);
  const rows = [];
  (s.activeChats || []).forEach(x => rows.push({ peerId:x.peerId, peerName:x.peerName, app:'Mensajes', href:`/chat.html?peer=${encodeURIComponent(x.peerId)}` }));
  (s.activeVoiceCalls || []).forEach(x => rows.push({ peerId:x.peerId, peerName:x.peerName, app:'Llamadas', href:'/call.html' }));
  if (!rows.length) { emptyRow(body, 4, 'No hay sesiones de aplicaciones activas.'); return; }
  rows.forEach(row => {
    const tr = document.createElement('tr');
    const sessionTelem = (s.quicTelemetry || []).find(qt => qt.peerId === row.peerId && qt.protocolName?.toLowerCase()?.includes(row.app.toLowerCase()));
    const telemetryDetail = sessionTelem?.telemetry
      ? `RTT ${sessionTelem.telemetry.rttMs} ms · CWND ${QP.fmtBytes(sessionTelem.telemetry.sendCongestionWindow)}` : '';
    const detailText = [row.detail, telemetryDetail].filter(Boolean).join(' · ') || '—';
    tr.append(td(row.peerName || row.canonicalId || QP.canonicalId(row.peerId)), td(row.app), td(detailText));
    const action = document.createElement('td');
    const a = document.createElement('a');
    a.className = 'btn sm accent';
    a.href = row.href;
    a.textContent = 'Abrir';
    action.appendChild(a);
    tr.appendChild(action);
    body.appendChild(tr);
  });
}

function renderRequests(items, snapshot) {
  const panel = byId('requestsPanel'); const list = byId('requestsList'); QP.clear(list); panel.classList.toggle('hidden', !items.length);
  items.forEach(item => {
    const row = QP.el('div', 'petition-row');
    const peer = QP.identity.findPeer(item.peerId, snapshot) || {id: item.peerId, name: item.peerName || 'Contacto'};
    const legacy = normalizeProtocolName(item.protocolName) === 'watch';
    const copy = QP.el('div', 'peer-copy');
    copy.append(QP.identity.createCapsule(peer, {snapshot, size: 'compact'}),
      QP.el('div', 'peer-meta', legacy ? 'Invitación a una sala anterior. Puedes rechazarla o dejar que caduque.' : item.protocolName || item.protocolId));
    const actions = QP.el('div', 'row-actions');
    if (!legacy) actions.append(QP.button('Aceptar y abrir', 'green', () => respondPetition(item, true)));
    actions.append(QP.button('Rechazar', 'danger', () => respondPetition(item, false)));
    row.append(copy, actions); list.appendChild(row);
  });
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

async function reconnectSavedPeer(certHash) { try { await QP.api('/api/connect-saved-peer',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({certHash})}); QP.toast('Reconexión solicitada'); } catch(e){ QP.toast(e.message, 'error'); } refreshDashboard(); }
async function toggleSavedAutoConnect(certHash, autoConnect, continuousWanSearch) {
  try {
    await QP.api('/api/toggle-saved-peer-autoconnect', {
      method: 'POST', headers: {'Content-Type': 'application/json'},
      body: JSON.stringify({certHash, autoConnect, continuousWanSearch})
    });
  } catch (error) { QP.toast(error.message, 'error'); }
  await refreshDashboard();
}
async function setSavedPeerPermission(certHash,permission,allowed) { try { await QP.api('/api/peer/automatic-permission',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({certHash,permission,allowed})}); QP.toast(allowed?'Permiso automático concedido':'Permiso automático revocado'); } catch(e){ QP.toast(e.message,'error'); } refreshDashboard(); }
async function deleteSavedPeer(item) {
  const network = item.isTor || item.networkType === 'Tor' || item.onionAddress ? 'Tor' : 'WAN';
  if (!await QP.confirmAction({
    title: '¿Eliminar el contacto guardado?',
    message: `Se eliminará «${item.name || 'Contacto guardado'}» (${network}) de la libreta de este dispositivo.`,
    confirmLabel: 'Eliminar contacto',
    danger: true
  })) return;
  try {
    const result = await QP.api('/api/saved-peer-delete', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({certHash:item.certHash})});
    QP.toast(result?.removed === false ? 'El contacto ya no estaba guardado.' : 'Contacto eliminado de la libreta');
  } catch (error) { QP.toast(error.message, 'error'); }
  refreshDashboard();
}

async function clearOfflineSavedPeers() {
  const clear = body => QP.api('/api/saved-peers-clear-offline', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(body)});
  try {
    const {offline = []} = await clear({});
    if (!offline.length) { QP.toast('No hay contactos desconectados'); return; }
    const names = offline.slice(0, 8).map(contact => contact.name).join(', ') + (offline.length > 8 ? ` y ${offline.length - 8} más` : '');
    if (!await QP.confirmAction({
      title: offline.length === 1 ? '¿Eliminar 1 contacto desconectado?' : `¿Eliminar ${offline.length} contactos desconectados?`,
      message: `Se eliminarán de la libreta: ${names}. Perderán la confianza y los permisos; para recuperarlos tendrás que volver a invitarlos.`,
      confirmLabel: 'Eliminar contactos',
      danger: true
    })) return;
    const result = await clear({certHashes: offline.map(contact => contact.certHash)});
    QP.toast(`Se han eliminado ${result.removedCount || 0} contactos desconectados`);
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
async function trustPeer(peerId,trust){try{await QP.api('/api/peer/trust',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId,certHash:dashboardStatus.peers.find(p=>p.id===peerId)?.certHash,trust})});QP.toast(trust?'Contacto de confianza':'Confianza retirada');}catch(e){QP.toast(e.message, 'error');}refreshDashboard();}
async function savePeer(peerId,save){try{await QP.api('/api/save-peer',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId,save,autoConnect:true})});QP.toast(save?'Contacto guardado':'Contacto retirado de la libreta');}catch(e){QP.toast(e.message, 'error');}refreshDashboard();}
async function connectPeerDirect(peerId){try{const r=await QP.api('/api/peer/connect',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId})});if(r.success){QP.toast('Estableciendo conexión…','success');}else{QP.toast(r.error||'No se pudo conectar','error');}}catch(e){QP.toast(e.message,'error');}refreshDashboard();}
async function disconnectPeer(peerId){try{await QP.api('/api/disconnect-peer',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId})});}catch(e){QP.toast(e.message, 'error');}refreshDashboard();}
async function saveAllPeers(){try{const r=await QP.api('/api/save-all-peers',{method:'POST',headers:{'Content-Type':'application/json'},body:'{}'});QP.toast(`${r.savedCount} contactos guardados`);}catch(e){QP.toast(e.message, 'error');}refreshDashboard();}
async function cancelInterrogation(id){try{await QP.api('/api/cancel-interrogation',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({id})});QP.toast('Intento de conexión cancelado');}catch(e){QP.toast(e.message, 'error');}refreshDashboard();}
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
      if (explicit) QP.toast('El portapapeles está vacío.', 'info');
      return;
    }

    const match = rawText.match(/(?:qp|qphp):\/\/[^\s"'<>]+/i);
    let candidate = match ? match[0] : null;
    if (/^qlan1\.(?:[A-Za-z0-9+/]{51}=|[A-Za-z0-9+/]{67}=)$/.test(rawText)) candidate = rawText;

    if (!candidate) {
      if (rawText.toLowerCase().includes('.onion') || (/^[A-Za-z0-9+/=_-]{30,}$/.test(rawText) && !rawText.includes(' '))) {
        candidate = rawText;
      }
    }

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
async function respondPetition(item,accept){try{await QP.api('/api/respond-petition',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({requestId:item.requestId,accept})});if(accept){const key=normalizeProtocolName(item.protocolName);const app=APP_DEFS.find(x=>x.key===key);if(app?.href)setTimeout(()=>{QP.navigate(key, key==='virtual-disk'?`${app.href}?shareWith=${encodeURIComponent(item.peerId)}`:key==='chat'?`${app.href}?peer=${encodeURIComponent(item.peerId)}`:app.href);},120);}}catch(e){QP.toast(e.message, 'error');}refreshDashboard();}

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
