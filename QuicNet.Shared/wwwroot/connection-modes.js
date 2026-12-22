(() => {
  let snapshot = null, submission = null, accepted = null, requestError = '';
  let acknowledgement = Promise.resolve();
  let latestIntent = 0;
  let savingWanPreference = false;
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
    renderLocalNetworkPermission(next.localNetworkPermission, enabled(next.wan, wan));
    renderDirectNetwork(next.directNetwork);
    renderDirectNetworkSummary(next, wan);
    renderWanPreferences(next.preferences);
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

  function renderTorTransport(state) {
    const select = document.getElementById('torTransportMode');
    if (!select) return;
    const button = document.getElementById('torTransportSave');
    const saved = Object.hasOwn(torTransportLabels, state?.transportMode) ? state.transportMode : 'AutoCascade';
    const current = document.getElementById('torTransportCurrent');
    const currentLabel = state ? torTransportLabels[saved] : 'Consultando…';
    if (current.textContent !== currentLabel) current.textContent = currentLabel;
    select.value = torTransportDraft ?? saved;
    const bridges = state?.bridgesAvailable !== false;
    for (const option of select.options) option.disabled = !bridges && ['Snowflake', 'Obfs4'].includes(option.value);
    select.disabled = !state || savingTorTransport;
    const enabledTor = enabled(state, started(state));
    button.disabled = select.disabled || select.selectedOptions[0]?.disabled || (select.value === saved && !state?.lastError);
    button.textContent = enabledTor ? 'Aplicar y reconectar Tor' : 'Guardar conexión Tor';
    const detail = document.getElementById('torTransportStatus');
    detail.dataset.error = String(!!torTransportError);
    const active = torTransportLabels[state?.activeTransport] ?? '';
    const pending = state && select.value !== saved;
    const cancel = document.getElementById('torTransportCancel');
    cancel.hidden = !pending && !torTransportError;
    cancel.disabled = savingTorTransport;
    const text = [
      state && 'Guardado · ' + torTransportLabels[saved],
      started(state) && active && 'En uso · ' + active,
      pending && 'Pendiente · ' + torTransportLabels[select.value],
      torTransportError || (savingTorTransport && 'Aplicando…')
    ].filter(Boolean).join(' — ');
    if (detail.textContent !== text) detail.textContent = text;
    const help = document.getElementById('torTransportHelp');
    const hint = bridges ? torDescriptions[select.value] : 'Este paquete de QuicNet solo incluye la conexión directa a Tor.';
    if (help.textContent !== hint) help.textContent = hint;
  }

  async function saveTorTransport(event) {
    event.preventDefault();
    if (savingTorTransport || document.getElementById('torTransportSave').disabled) return;
    const selected = document.getElementById('torTransportMode').value;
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

  function renderDirectNetwork(state) {
    const panel = document.getElementById('directNetworkDiagnostics');
    if (!panel) return;
    panel.hidden = !state;
    if (!state) return;
    document.getElementById('lanSocketStatus').textContent = state.lanListening ? `UDP ${state.lanPort}` : 'Inactiva';
    document.getElementById('checkHostFirewall').hidden = !state.canCheckFirewall;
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

  function renderWanPreferences(preferences) {
    if (savingWanPreference) return;
    const input = document.getElementById('reputationBlocking');
    if (!input) return;
    input.disabled = !preferences;
    input.checked = preferences?.ReputationBlockingEnabled ?? true;
  }

  async function saveWanPreference(input) {
    const feedback = document.getElementById('wanPreferencesFeedback');
    const checked = input.checked;
    savingWanPreference = true;
    input.setAttribute('aria-disabled', 'true');
    feedback.dataset.error = 'false';
    feedback.textContent = 'Guardando…';
    try {
      await QP.api('/api/wan/preferences', {
        method: 'POST', headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({reputationBlockingEnabled: checked})
      });
      feedback.textContent = 'Ajuste guardado.';
      await QP.getStatus(true).catch(() => QP.requestSync());
    } catch (error) {
      feedback.dataset.error = 'true';
      feedback.textContent = error.message;
    } finally {
      savingWanPreference = false;
      input.removeAttribute('aria-disabled');
      renderWanPreferences(snapshot?.preferences);
    }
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
    document.getElementById('torTransportMode')?.addEventListener('change', event => {
      torTransportDraft = event.currentTarget.value;
      torTransportError = '';
      renderTorTransport(snapshot?.tor);
    });
    const descriptions = document.getElementById('torTransportDescriptions');
    if (descriptions && !descriptions.childElementCount) {
      for (const [mode, hint] of Object.entries(torDescriptions)) {
        const row = document.createElement('p'), label = document.createElement('strong');
        label.textContent = torTransportLabels[mode];
        row.append(label, ' · ' + hint);
        descriptions.append(row);
      }
    }
    document.getElementById('torTransportCancel')?.addEventListener('click', () => {
      torTransportDraft = null;
      torTransportError = '';
      renderTorTransport(snapshot?.tor);
      document.getElementById('torTransportMode').focus();
    });
    document.getElementById('torTransportForm')?.addEventListener('submit', saveTorTransport);
    document.querySelectorAll('button[data-connection-mode]').forEach(button => button.addEventListener('click', () => select(button)));
    const reputation = document.getElementById('reputationBlocking');
    reputation?.addEventListener('click', event => { if (savingWanPreference) event.preventDefault(); });
    reputation?.addEventListener('change', () => saveWanPreference(reputation));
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
    document.getElementById('checkHostFirewall')?.addEventListener('click', async event => {
      const button = event.currentTarget;
      const status = document.getElementById('hostFirewallStatus');
      button.disabled = true;
      status.textContent = 'Consultando la política efectiva de Windows…';
      try {
        const profiles = await QP.api('/api/local-network/firewall');
        const names = {Domain:'Dominio', Private:'Privado', Public:'Público'};
        const defaults = {Block:'bloquea', Allow:'permite'};
        status.textContent = profiles.length ? profiles.map(profile => {
          const policy = profile.enabled === 'False' ? 'firewall desactivado' :
            profile.allowInboundRules === 'False' ? 'bloquea la entrada incluso con reglas de permiso' :
            defaults[profile.defaultInboundAction] ? `${defaults[profile.defaultInboundAction]} la entrada por defecto` : 'política de entrada sin determinar';
          return `${names[profile.name] || profile.name} · ${policy}`;
        }).join(' · ') : 'Windows no ha informado de ningún perfil activo.';
      } catch (error) { status.textContent = error.message; }
      finally { button.disabled = false; }
    });
    document.getElementById('localInvitationCodes')?.addEventListener('click', async () => {
      const list = document.getElementById('localInvitationList');
      const feedback = document.getElementById('localInvitationFeedback');
      list.replaceChildren();
      feedback.textContent = 'Buscando direcciones de la red local…';
      try {
        const codes = await QP.api('/api/local-network/invitations');
        feedback.textContent = codes.length ? 'Comparte el código del enlace que usáis los dos dispositivos.' :
          'QuicNet no tiene una dirección local disponible.';
        for (const {address, code} of codes) {
          const row = document.createElement('div');
          const label = document.createElement('p');
          label.textContent = address;
          const value = document.createElement('input');
          value.className = 'input mono';
          value.readOnly = true;
          value.value = code;
          value.setAttribute('aria-label', 'Código para ' + address);
          const copy = document.createElement('button');
          copy.className = 'btn sm';
          copy.type = 'button';
          copy.textContent = 'Copiar código';
          copy.setAttribute('aria-label', 'Copiar código para ' + address);
          copy.addEventListener('click', async () => {
            if (!await QP.copy(code)) { value.focus(); value.select(); }
          });
          row.append(label, value, copy);
          list.append(row);
        }
      } catch (error) { feedback.textContent = error.message; }
    });
    const workspaceTop = document.querySelector('.workspace-top');
    document.getElementById('watchFrame')?.addEventListener('load', applyWatchPalette);
    new ResizeObserver(() => {
      document.documentElement.style.setProperty('--workspace-top-height', `${workspaceTop.offsetHeight}px`);
    }).observe(workspaceTop);
    QP.on('status_updated', render);
    render(QP.state.status);
  });
})();
