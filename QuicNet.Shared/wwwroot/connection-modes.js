(() => {
  let snapshot = null, submission = null, accepted = null, requestError = '';
  let acknowledgement = Promise.resolve();
  let latestIntent = 0;
  let torTransportDraft = null, savingTorTransport = false, torTransportError = '';
  const torTransportLabels = {AutoCascade: 'Automático', Direct: 'Directa', Snowflake: 'Snowflake', Obfs4: 'obfs4'};
  const started = state => !!(state?.isStarted ?? state?.running);
  const enabled = (state, fallback) => !!(state?.desiredEnabled ?? state?.enabled ?? fallback);
  const mode = (wan, tor) => wan ? tor ? 'both' : 'wan' : tor ? 'tor' : 'off';
  const actualMode = status => mode(started(status?.wan), started(status?.tor));
  const applying = transition => ['applying', 'canceling-tor'].includes(transition?.phase);
  const currentTransition = () => submission || accepted || snapshot?.connectionMode;
  const names = {
    wan: 'Conexiones directas · WAN', tor: 'Conexiones solo por Tor · WAN desactivada',
    both: 'WAN y Tor activos', off: 'Servicios de conexión desactivados'
  };

  function applyWatchPalette() {
    const watchRoot = document.getElementById('watchFrame')?.contentDocument?.documentElement;
    if (watchRoot) watchRoot.dataset.connectionMode = document.documentElement.dataset.connectionMode ?? 'wan';
  }

  // Tor falta en este equipo: se pregunta una vez por cada intento de activarlo.
  let torDownloadAsked = null;
  async function askTorDownload(attempt) {
    if (torDownloadAsked === attempt) return;
    torDownloadAsked = attempt;
    try {
      const receipt = await QuicNetExternal.post('/api/tor-download');
      if (receipt) { accepted = receipt; render(); }
    } catch (error) { QP.toast(error.message, 'error'); }
  }

  function render(next = snapshot) {
    if (!next) return;
    if (next.connectionMode?.id > (snapshot?.connectionMode?.id ?? 0)) requestError = '';
    snapshot = next;
    if (accepted && next.connectionMode?.id >= accepted.id) accepted = null;
    const transition = currentTransition();
    const wan = started(next.wan), tor = started(next.tor);
    const working = applying(transition);
    const wanted = working ? transition.target : mode(enabled(next.wan, wan), enabled(next.tor, tor));
    const actual = actualMode(next);
    const ready = !working && wanted === actual;
    if (!working && next.tor?.downloadRequired && ['tor', 'both'].includes(wanted)) void askTorDownload(transition?.id ?? 0);
    renderLocalNetworkPermission(next.localNetworkPermission, enabled(next.wan, wan));
    renderDirectNetwork(next.directNetwork);
    renderMobileData(next.directNetwork);
    renderDirectNetworkSummary(next, wan);
    renderTorTransport(next.tor);
    const invitations = document.getElementById('localInvitationCodes');
    if (invitations) invitations.disabled = !wan || next.localNetworkPermission?.granted === false;
    const displayMode = ready ? actual : 'transition';
    const headerLabel = {wan: 'WAN', tor: 'Tor', both: 'WAN y Tor', off: 'Sin conexión', transition: 'Cambiando…'}[displayMode];
    QP.setText('headerModeLabel', headerLabel);
    document.querySelector('#connectionMenu > summary').setAttribute('aria-label', 'Modo de conexión · ' + headerLabel);
    document.getElementById('headerModeIcon').setAttribute('href', actual === 'tor' ? '#network-icon-tor' : '#network-icon-wan');
    const root = document.documentElement;
    if (root.dataset.connectionMode !== displayMode) {
      root.dataset.connectionMode = displayMode;
      const themeColor = document.querySelector('meta[name=theme-color]');
      themeColor.content = getComputedStyle(root).getPropertyValue('--bg').trim();
      applyWatchPalette();
    }
    for (const button of document.querySelectorAll('button[data-connection-mode]')) {
      const target = button.dataset.connectionMode;
      button.setAttribute('aria-pressed', String(ready && target === actual));
      button.setAttribute('aria-disabled', 'false');
      button.dataset.pending = String(working && target === wanted);
    }

    const error = requestError || (!working && (transition?.error || (!ready && (
      ((wanted === 'tor' || wanted === 'both') && next.tor?.lastError) ||
      ((wanted === 'wan' || wanted === 'both') && next.wan?.lastError)))));
    let text = names[actual];
    if (error) text = `No se pudo completar el cambio: ${error}`;
    else if (transition?.phase === 'canceling-tor') text = 'Cancelando el arranque de Tor…';
    else if (!ready) {
      const progress = next.tor?.bootstrapProgress;
      if (wanted === 'tor' && wan) text = 'Deteniendo WAN…';
      else if ((wanted === 'tor' || wanted === 'both') && !tor) text = `Iniciando Tor${progress > 0 ? ` · ${progress}%` : '…'}`;
      else if (wanted === 'wan') text = tor ? 'Deteniendo Tor…' : 'Activando WAN…';
      else text = 'Actualizando servicios de conexión…';
    }
    for (const id of ['headerNetworkStatus', 'settingsConnectionModeStatus']) {
      const node = document.getElementById(id);
      if (!node) continue;
      const header = id === 'headerNetworkStatus';
      const settled = ready && !error && actual !== 'off';
      const message = header && settled && actual === 'both' ? '' : text;
      if (node.textContent !== message) node.textContent = message;
      node.dataset.error = String(!!error);
      if (header) node.classList.toggle('sr-only', settled);
    }
  }

  const torDescriptions = {
    AutoCascade:'Recomendado. Prueba Directa, Snowflake y después obfs4 hasta conectar.',
    Direct:'Conecta a Tor sin puente si tu red lo permite.',
    Snowflake:'Utiliza intermediarios voluntarios cuando falla la conexión directa.',
    Obfs4:'Usa un puente que disimula el tráfico de Tor en redes restrictivas.'
  };

  function torTransportChoices() {
    const group = document.getElementById('torTransportMode');
    if (!group || group.childElementCount) return;
    for (const [value, hint] of Object.entries(torDescriptions)) {
      const input = Object.assign(document.createElement('input'), {type: 'radio', name: 'torTransport', value});
      const copy = QP.el('span', 'set-copy'), use = QP.el('small', 'set-choice-use', 'En uso');
      use.hidden = true;
      copy.append(QP.el('strong', '', torTransportLabels[value]), QP.el('small', '', hint));
      const choice = QP.el('label', 'set-choice');
      choice.append(input, copy, use);
      group.append(choice);
    }
  }

  function renderTorTransport(state) {
    const group = document.getElementById('torTransportMode');
    if (!group) return;
    const button = document.getElementById('torTransportSave');
    const saved = Object.hasOwn(torTransportLabels, state?.transportMode) ? state.transportMode : 'AutoCascade';
    const current = document.getElementById('torTransportCurrent');
    const currentLabel = state ? torTransportLabels[saved] : 'Consultando…';
    if (current.textContent !== currentLabel) current.textContent = currentLabel;
    const chosen = torTransportDraft ?? saved;
    const bridges = state?.bridgesAvailable !== false;
    const unavailable = value => !bridges && ['Snowflake', 'Obfs4'].includes(value);
    for (const choice of group.children) {
      const input = choice.querySelector('input');
      input.checked = input.value === chosen;
      input.disabled = !state || savingTorTransport || unavailable(input.value);
      choice.querySelector('.set-choice-use').hidden = !started(state) || state.activeTransport !== input.value;
    }
    const enabledTor = enabled(state, started(state));
    button.disabled = !state || savingTorTransport || unavailable(chosen) || (chosen === saved && !state?.lastError);
    button.hidden = button.disabled && !savingTorTransport;
    button.textContent = enabledTor ? 'Aplicar y reconectar Tor' : 'Guardar conexión Tor';
    const detail = document.getElementById('torTransportStatus');
    detail.dataset.error = String(!!torTransportError);
    const pending = state && chosen !== saved;
    const cancel = document.getElementById('torTransportCancel');
    cancel.hidden = !pending && !torTransportError;
    cancel.disabled = savingTorTransport;
    const text = torTransportError || (savingTorTransport ? 'Aplicando…' :
      pending ? `Se usará ${torTransportLabels[chosen]} en lugar de ${torTransportLabels[saved]}.` : '');
    if (detail.textContent !== text) detail.textContent = text;
    document.getElementById('torTransportHelp').hidden = bridges;
  }

  async function saveTorTransport(event) {
    event.preventDefault();
    if (savingTorTransport || document.getElementById('torTransportSave').disabled) return;
    const selected = document.querySelector('#torTransportMode input:checked').value;
    if (started(snapshot?.tor) && snapshot.peers?.some(peer => peer.isQuicConnected &&
      (peer.activeTransport?.toLowerCase() === 'tor' || peer.isTor))) {
      if (!await QP.confirmAction({title: '¿Reconectar Tor?',
        message: 'Las conexiones y transferencias activas por Tor se interrumpirán.', confirmLabel: 'Aplicar y reconectar'})) return;
    }
    savingTorTransport = true;
    torTransportError = '';
    renderTorTransport(snapshot?.tor);
    try {
      await QP.api('/api/tor-transport', {method: 'POST', body: JSON.stringify({mode: selected})});
      torTransportDraft = null;
      render(await QP.getStatus(true));
    } catch (error) { torTransportError = error.message; }
    finally { savingTorTransport = false; renderTorTransport(snapshot?.tor); }
  }

  function renderLocalNetworkPermission(permission, wanEnabled) {
    const panel = document.getElementById('localNetworkPermission');
    if (!panel) return;
    panel.hidden = !permission || !wanEnabled;
    if (panel.hidden) return;
    const message = document.getElementById('localNetworkPermissionMessage');
    const text = permission.granted ? 'Android permite el acceso a la red local.' :
      'Permite el acceso a la red local para encontrar y conectar con contactos cercanos.';
    if (message.textContent !== text) message.textContent = text;
    document.getElementById('requestLocalNetworkPermission').hidden = permission.granted || !permission.canRequest;
    document.getElementById('openLocalNetworkPermissionSettings').hidden = permission.granted || !permission.canOpenSettings;
  }

  let savingMobileData = false;
  function renderMobileData(network) {
    const toggle = document.getElementById('mobileDataLargeTransfers');
    if (!toggle || !network || savingMobileData) return;
    toggle.checked = !!network.largeTransfersOverMobileData;
    toggle.disabled = false;
  }
  async function saveMobileData(event) {
    const toggle = event.target;
    savingMobileData = toggle.disabled = true;
    try {
      await QP.api('/api/wan/mobile-data', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({largeTransfers: toggle.checked})});
      await QP.getStatus(true);
    } catch (error) { QP.toast(error.message, 'error'); }
    finally {
      savingMobileData = false;
      renderMobileData(QP.state.status?.directNetwork);
    }
  }

  function renderDirectNetwork(state) {
    const row = document.getElementById('lanSocketRow');
    if (!row) return;
    row.hidden = !state;
    if (!state) return;
    document.getElementById('lanSocketStatus').textContent = state.lanListening ? `Activo · UDP ${state.lanPort}` : 'Inactivo';
    document.getElementById('hostFirewallRow').hidden = !state.canCheckFirewall;
  }

  // QuicNet looks at the firewall by itself and only speaks up when Windows would turn contacts away.
  const firewallNames = {Domain: 'de dominio', Private: 'privada', Public: 'pública'};
  let firewall = null, firewallCheckedAt = 0, checkingFirewall = null;
  const firewallBlocks = profile => profile.blocksApp;

  function renderFirewall() {
    const usable = started(snapshot?.wan) && !!snapshot.directNetwork?.canCheckFirewall;
    const blocked = usable && firewall ? firewall.filter(firewallBlocks) : [];
    const closed = blocked.some(profile => profile.allowInboundRules === 'False');
    const networks = blocked.map(profile => firewallNames[profile.name] || profile.name).join(' y ');
    const notice = document.getElementById('hostFirewallNotice');
    if (notice) {
      notice.hidden = !blocked.length;
      QP.setText('hostFirewallTitle', closed ? 'Windows bloquea todas las conexiones entrantes' : 'El firewall de Windows no permite QuicNet');
      QP.setText('hostFirewallMessage', closed
        ? 'Tus contactos pueden no llegar a ti. Abre Seguridad de Windows → Firewall y protección de red, entra en tu red y desactiva el bloqueo de todas las conexiones entrantes.'
        : `Estás en una red ${networks}. Tus contactos pueden no encontrarte en la red local ni conectar contigo.`);
      document.getElementById('allowInFirewall').hidden = closed;
      if (firewall) QP.setText('hostFirewallStatus', blocked.length ? 'Bloquea a QuicNet' :
        !firewall.length ? 'Sin redes activas' : firewall.every(profile => profile.enabled === 'False') ? 'Desactivado, no bloquea a QuicNet' :
        firewall.some(profile => profile.enabled !== 'False' && !profile.appRule) ? 'Sin determinar' : 'Permite QuicNet');
    }
    let dismissed = false;
    try { dismissed = localStorage.getItem('qp_firewall_notice') === networks; } catch { }
    const alert = document.getElementById('firewallAlert');
    alert?.classList.toggle('hidden', !blocked.length || dismissed);
    if (alert) alert.dataset.networks = networks;
    document.getElementById('firewallAlertAllow')?.toggleAttribute('data-guide', closed);
    QP.setText('firewallAlertAllow', closed ? 'Ver cómo' : 'Permitir QuicNet');
  }

  function checkFirewall(maxAge = Infinity) {
    if (!started(snapshot?.wan) || !snapshot.directNetwork?.canCheckFirewall) return renderFirewall();
    if (checkingFirewall || (firewallCheckedAt && Date.now() - firewallCheckedAt < maxAge)) return renderFirewall();
    firewallCheckedAt = Date.now();
    checkingFirewall = QP.api('/api/local-network/firewall').then(profiles => { firewall = profiles; },
      () => { firewall = null; QP.setText('hostFirewallStatus', 'No se pudo comprobar'); })
      .finally(() => { checkingFirewall = null; renderFirewall(); });
  }

  async function allowInFirewall(event) {
    const button = event.currentTarget;
    if (button.hasAttribute('data-guide')) return QP.navigate('settings', '/settings.html?section=connection');
    const networks = document.getElementById('firewallAlert')?.dataset.networks;
    if (!await QP.confirmAction({title: '¿Permitir QuicNet en el firewall?',
      message: `Windows te pedirá autorización. Se añadirá una regla que deja entrar conexiones UDP solo a QuicNet y solo en redes de tipo ${networks}, y se desactivará cualquier regla que lo bloquee. El firewall seguirá activo.`,
      confirmLabel: 'Permitir QuicNet'})) return;
    button.disabled = true;
    try {
      firewall = await QP.api('/api/local-network/firewall', {method: 'POST'});
      firewallCheckedAt = Date.now();
      QP.toast('El firewall de Windows ya permite QuicNet.', 'success');
    } catch (error) { QP.toast(error.message, 'error'); }
    finally { button.disabled = false; renderFirewall(); }
  }

  // One line per network of this device. The code itself is only useful once copied.
  async function loadLocalInvitations() {
    const list = document.getElementById('localInvitationList');
    const feedback = document.getElementById('localInvitationFeedback');
    try {
      const codes = await QP.api('/api/local-network/invitations');
      feedback.textContent = codes.length ? 'Para un dispositivo conectado a tu misma red, aunque no haya Internet. Copia el de la red que compartís.' :
        'QuicNet no tiene ahora ninguna dirección en la red local.';
      const version = item => item.address.includes(':') ? 1 : 0;
      list.replaceChildren(...codes.sort((a, b) => version(a) - version(b)).map(({address, code, network}) => {
        const kind = address.includes(':') ? 'IPv6' : 'IPv4';
        const copy = QP.el('span', 'set-copy');
        const value = QP.el('small', 'mono', address);
        copy.append(QP.el('strong', '', network || 'Red local'), value);
        const button = QP.button('Copiar código', 'btn', async () => {
          if (await QP.copy(code)) return;
          value.textContent = code;
          getSelection().selectAllChildren(value);
        });
        button.setAttribute('aria-label', 'Copiar código para ' + address);
        const row = QP.el('li');
        row.append(copy, QP.el('span', 'set-tag', kind), button);
        return row;
      }));
    } catch (error) { feedback.textContent = error.message; }
  }

  function renderDirectNetworkSummary(status, wan) {
    const summary = document.getElementById('settingsDirectNetworkSummary');
    if (!summary) return;
    const mapping = status.directNetwork?.routerPorts?.state;
    const discovery = status.discovery?.wan ?? status.discovery;
    let text = '';
    if (wan) {
      if (status.localNetworkPermission?.granted === false) text = 'La búsqueda en la red local necesita permiso de Android.';
      else if (mapping === 'unavailable') text = 'El router no ha abierto un puerto. QuicNet puede intentar conectar por otras rutas directas.';
      else if (mapping === 'checking') text = 'Comprobando la apertura de puertos del router…';
      else if (discovery?.running && discovery.connectedRelays > 0) text = 'Buscando contactos mediante los servidores de descubrimiento.';
      else if (discovery?.running) text = 'Esperando a los servidores de descubrimiento…';
      else if (mapping === 'mapped') text = 'El puerto de escucha está abierto en el router.';
    }
    if (summary.textContent !== text) summary.textContent = text;
    summary.dataset.attention = String(wan && (mapping === 'unavailable' || status.localNetworkPermission?.granted === false));
  }

  async function submit(target) {
    latestIntent++;
    const previous = currentTransition();
    const intent = {target, phase: target === 'wan' && applying(previous) && previous.target !== 'wan' ? 'canceling-tor' : 'applying'};
    submission = intent;
    requestError = '';
    render();
    // Order the acknowledgements from this window without serializing transport startup in the browser.
    const response = acknowledgement.then(() => QP.api('/api/connection-mode', {
      method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({mode: target}),
      signal: AbortSignal.timeout(10000)
    }));
    acknowledgement = response.catch(() => {});
    try {
      const receipt = await response;
      if (submission === intent) accepted = receipt;
      return receipt;
    } catch (error) {
      if (submission === intent) requestError = error.message;
      throw error;
    } finally {
      if (submission === intent) {
        submission = null;
        render();
      }
    }
  }

  function waitForReady(receipt) {
    return new Promise((resolve, reject) => {
      const finish = (result, error) => {
        clearTimeout(timeout);
        unsubscribe();
        if (error) reject(error);
        else resolve(result);
      };
      const check = status => {
        const transition = status?.connectionMode;
        if (!transition || transition.id < receipt.id) return;
        if (transition.id > receipt.id || transition.phase === 'superseded') finish(false);
        else if (transition.phase === 'failed') finish(false, new Error(transition.error || 'No se pudo activar la red.'));
        else if (transition.phase === 'ready') finish(actualMode(status) === receipt.target);
      };
      const unsubscribe = QP.on('status_updated', check);
      const timeout = setTimeout(() => finish(false, new Error('La red aún no está lista. Comprueba el estado en la cabecera.')), 10 * 60 * 1000);
      check(QP.state.status);
    });
  }

  async function request(target) {
    try {
      const response = submit(target);
      const intent = latestIntent;
      const ready = await waitForReady(await response);
      return ready && intent === latestIntent;
    } catch (error) {
      QP.toast(error.message, 'error');
      return false;
    }
  }

  async function select(button) {
    const target = button.dataset.connectionMode;
    const menu = button.closest('#connectionMenu');
    if (menu) {
      menu.open = false;
      menu.querySelector('summary').focus();
    }
    const transition = currentTransition();
    if (!snapshot || button.getAttribute('aria-pressed') === 'true' || (applying(transition) && transition.target === target)) return;
    const leaving = target === 'tor' ? 'wan' : 'tor';
    const hasActiveConnections = target !== 'both' && started(snapshot[leaving]) && snapshot.peers?.some(peer => {
      const transport = peer.activeTransport?.toLowerCase() || (peer.isTor || peer.networkType === 'Tor' ? 'tor' : 'wan');
      return peer.isQuicConnected && transport === leaving;
    });
    if (hasActiveConnections) {
      const destination = target === 'tor' ? 'Tor' : 'WAN';
      const source = leaving === 'wan' ? 'WAN' : 'Tor';
      const confirmed = await QP.confirmAction({
        title: `¿Cambiar a ${destination}?`,
        message: `Se cerrarán las conexiones activas por ${source}, incluidas las llamadas y transferencias en curso por esa red.`,
        confirmLabel: `Cambiar a ${destination}`
      });
      if (!confirmed) return;
    }
    try { await submit(target); }
    catch { /* The header shows the error without blocking further selections. */ }
  }

  QP.connectionModes = {request};
  document.addEventListener('DOMContentLoaded', () => {
    torTransportChoices();
    document.getElementById('torTransportMode')?.addEventListener('change', event => {
      torTransportDraft = event.target.value;
      torTransportError = '';
      renderTorTransport(snapshot?.tor);
    });
    document.getElementById('torTransportCancel')?.addEventListener('click', () => {
      torTransportDraft = null;
      torTransportError = '';
      renderTorTransport(snapshot?.tor);
      document.querySelector('#torTransportMode input:checked').focus();
    });
    document.getElementById('torTransportForm')?.addEventListener('submit', saveTorTransport);
    document.querySelectorAll('button[data-connection-mode]').forEach(button => button.addEventListener('click', () => select(button)));
    document.getElementById('requestLocalNetworkPermission')?.addEventListener('click', async event => {
      const button = event.currentTarget;
      button.disabled = true;
      try {
        const permission = await QP.api('/api/local-network/request-permission', {method: 'POST'});
        if (snapshot) render({...snapshot, localNetworkPermission: permission});
        if (button.hidden && document.getElementById('localNetworkPermission')?.checkVisibility()) {
          const settings = document.getElementById('openLocalNetworkPermissionSettings');
          (settings.hidden ? document.getElementById('localNetworkPermissionMessage') : settings).focus();
        }
      } catch (error) { QP.toast(error.message, 'error'); }
      finally { button.disabled = false; }
    });
    document.getElementById('openLocalNetworkPermissionSettings')?.addEventListener('click', async () => {
      try { await QP.api('/api/local-network/system-settings', {method: 'POST'}); }
      catch (error) { QP.toast(error.message, 'error'); }
    });
    document.getElementById('allowInFirewall')?.addEventListener('click', allowInFirewall);
    document.getElementById('firewallAlertAllow')?.addEventListener('click', allowInFirewall);
    document.getElementById('firewallAlertDismiss')?.addEventListener('click', () => {
      try { localStorage.setItem('qp_firewall_notice', document.getElementById('firewallAlert').dataset.networks); } catch { }
      document.getElementById('firewallAlert').classList.add('hidden');
    });
    document.getElementById('mobileDataLargeTransfers')?.addEventListener('change', saveMobileData);
    document.getElementById('wanConnectionDetails')?.addEventListener('toggle', event => {
      if (event.target.open) void loadLocalInvitations();
    });
    QP.on('settings_section_changed', ({section}) => { if (section === 'connection') checkFirewall(60000); });
    const workspaceTop = document.querySelector('.workspace-top');
    document.getElementById('watchFrame')?.addEventListener('load', applyWatchPalette);
    new ResizeObserver(() => {
      document.documentElement.style.setProperty('--workspace-top-height', `${workspaceTop.offsetHeight}px`);
    }).observe(workspaceTop);
    QP.on('status_updated', status => { render(status); checkFirewall(); });
    render(QP.state.status);
    checkFirewall();
  });
})();
