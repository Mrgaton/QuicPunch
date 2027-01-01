(() => {
  const app = window.QP;
  if (!app) return;
  let actionPending = false, channelPending = false, automaticPending = false, pinPending = false, lastStatus;
  let versionsRequested = false, versionsKey, versionButtons = [];
  let failureState;
  const failureTitles = {
    verification:'No se pudo verificar la actualización',
    permission:'Faltan permisos para actualizar',
    tor:'Tor todavía no está listo',
    network:'No se pudo conectar con el servidor',
    download:'No se pudo completar la descarga',
    pinned:'No se encuentra la versión fijada'
  };
  // Errors classified by the updater carry exception text. Explain the recovery
  // and keep the original under technical details.
  const failureAdvice = {
    verification:() => 'No se ha instalado nada y conservas la versión actual. Vuelve a buscar la actualización.',
    tor:automatic => 'QuicNet solo usa Tor y todavía no ha conectado.' + (automatic ? ' Volverá a intentarlo automáticamente.' : ' Espera a que conecte y vuelve a intentarlo.'),
    network:automatic => 'Comprueba tu conexión o prueba con otra red.' + (automatic ? ' QuicNet volverá a intentarlo automáticamente.' : ''),
    download:() => 'Comprueba tu conexión y vuelve a intentarlo.'
  };
  function rememberFailure(detail, kind, title) {
    const classified = !!kind;
    kind ||= /\b(?:firma|integridad|sha-?3|sha-?256|hash|verifica|manifiesto)/i.test(detail) ? 'verification' :
      /permis|acceso denegado/i.test(detail) ? 'permission' : /conexión|red|servidor/i.test(detail) ? 'network' : 'installation';
    failureState = {kind, detail, title:title || failureTitles[kind] || 'No se pudo actualizar', advice:classified ? failureAdvice[kind] : null};
  }
  function clearFailure() { failureState = null; }
  const failureMessage = status => failureState.advice?.(status?.Automatic) || failureState.detail;
  const notices = ['menuUpdate', 'mobileUpdate'];
  const narrowNotice = window.matchMedia?.('(max-width: 920px)');
  const closeMenuNotice = () => document.getElementById('menuUpdateNotice').hidePopover?.();
  narrowNotice?.addEventListener('change', event => { if (event.matches) closeMenuNotice(); });
  const labels = { idle: 'Pendiente de comprobar', checking: 'Buscando actualizaciones', current: 'QuicNet está al día', available: 'Hay una versión nueva',
    downloading: 'Descargando la actualización', ready: 'Lista para instalar', installing: 'Instalando la actualización', error: 'No se pudo actualizar' };
  const busyStages = ['checking', 'downloading', 'installing'];
  const verifying = status => status.Stage === 'downloading' && status.DownloadPhase === 'verifying';
  const percentOf = status => status.Total > 0 ? Math.min(100, Math.floor(status.Downloaded * 100 / status.Total)) : null;
  // With automatic updates off, a pending version is only offered in Settings.
  const pinned = status => status.PinnedBuild != null;
  const announces = status => status.Automatic !== false && !pinned(status) && status.LatestBuild > status.CurrentBuild;
  function renderNotices(status) {
    const blocked = failureState?.kind === 'verification';
    const disconnected = app.state.isWsConnected === false;
    const channelSelect = document.getElementById('updateChannel');
    if (channelSelect) channelSelect.disabled = disconnected || channelPending || actionPending || automaticPending || pinPending || busyStages.includes(status.Stage);
    const automatic = document.getElementById('updateAutomatic');
    if (automatic) {
      automatic.disabled = disconnected || automaticPending || pinned(status);
      app.setUnavailable?.(automatic.closest?.('.set-row'), pinned(status) ? 'Versión fijada' : '',
        'Con una versión fijada QuicNet no descarga ni instala versiones nuevas. Quita la fijación para volver a actualizar.');
    }
    // Choosing is possible while a download runs: it stops it.
    const locked = disconnected || actionPending || channelPending || automaticPending || pinPending || status.Stage === 'installing';
    const pin = document.getElementById('updatePin');
    if (pin) pin.disabled = locked;
    for (const button of versionButtons) button.disabled = locked || button.dataset.selectable === 'false';
    const newer = status.LatestBuild > status.CurrentBuild;
    const android = status.Platform === 'android-arm64';
    const announced = announces(status);
    const percent = percentOf(status);
    const title = verifying(status) ? 'Verificando actualización'
      : status.Stage === 'downloading' ? 'Descargando actualización'
      : status.Stage === 'installing' ? (android ? 'Instalando actualización' : 'Reiniciando para actualizar')
      : status.Stage === 'error' ? 'No se pudo actualizar' : 'Actualización disponible';
    const version = 'Versión ' + status.LatestVersion + ((status.LatestChannel || status.Channel) === 'beta' ? ' · Beta' : ' · Estable');
    const detail = verifying(status) ? version
      : status.Stage === 'downloading' ? (percent === null ? 'Preparando descarga…' : percent + ' % descargado')
      : ['installing', 'error'].includes(status.Stage) && status.Message ? status.Message
      : status.Stage === 'checking' ? 'Comprobando la nueva versión…'
      : status.Message ? version + ' · ' + status.Message : version;
    const trigger = document.getElementById('menuUpdateTrigger');
    const announcement = document.getElementById('menuUpdateAnnouncement');
    trigger.hidden = !announced;
    trigger.title = title;
    trigger.setAttribute('aria-label', title);
    if (!announced) closeMenuNotice();
    const message = announced ? title : '';
    if (announcement.textContent !== message) announcement.textContent = message;
    for (const prefix of notices) {
      document.getElementById(prefix + 'Notice').hidden = !announced;
      document.getElementById(prefix + 'Title').textContent = title;
      document.getElementById(prefix + 'Detail').textContent = failureState && !busyStages.includes(status.Stage) ? failureMessage(status) : detail || '';
      const progress = document.getElementById(prefix + 'Progress');
      progress.hidden = status.Stage !== 'downloading' || verifying(status);
      progress.value = status.Downloaded; progress.max = status.Total || 1;
      const button = document.getElementById(prefix + 'Install');
      button.disabled = blocked || disconnected || actionPending || channelPending || automaticPending || busyStages.includes(status.Stage);
      button.textContent = actionPending ? 'Preparando…' : verifying(status) ? 'Verificando…' : status.Stage === 'downloading' ? 'Descargando…'
        : status.Stage === 'installing' ? 'Instalando…' : android ? 'Instalar actualización' : 'Instalar y reiniciar';
    }
    // With a pinned version, what can be installed is that one and nothing else.
    const installable = pinned(status) ? status.PinnedBuild !== status.CurrentBuild && status.ErrorKind !== 'pinned' : newer;
    document.getElementById('updateInstall').disabled = blocked || disconnected || actionPending || channelPending || automaticPending || pinPending || busyStages.includes(status.Stage);
    document.getElementById('updateInstall').hidden = blocked || !['available', 'ready', 'error'].includes(status.Stage) || !installable;
    const userInstall = document.getElementById('updateInstallForUser');
    if (userInstall) {
      userInstall.hidden = blocked || !status.CanInstallForUser || !installable || !['available', 'ready', 'error'].includes(status.Stage);
      userInstall.disabled = document.getElementById('updateInstall').disabled;
    }
    document.getElementById('updateCheck').hidden = ['downloading', 'installing'].includes(status.Stage);
    document.getElementById('updateCheck').disabled = disconnected || actionPending || channelPending || automaticPending || busyStages.includes(status.Stage);
  }
  function message(text, failed) {
    for (const id of ['menuUpdateDetail','mobileUpdateDetail'])
      document.getElementById(id)?.setAttribute('data-error', String(failed));
    const node = document.getElementById('updateMessage');
    node.setAttribute('role',failed ? 'alert' : 'status');
    if (node.textContent !== text) node.textContent = text;
  }
  // The headline, its explanation and the technical details always describe the same state.
  function renderState(status) {
    const busy = busyStages.includes(status.Stage), failed = !!failureState && !busy;
    document.getElementById('updateState').setAttribute('data-state', failed ? 'error' : busy ? 'busy'
      : ['available', 'ready'].includes(status.Stage) ? 'available' : status.Stage === 'current' ? 'current' : 'idle');
    const headline = failed ? failureState.title : verifying(status) ? 'Verificando la actualización'
      : status.Stage === 'current' && pinned(status) ? 'Versión fijada'
      : status.Stage === 'available' && pinned(status) ? 'QuicNet ' + status.PinnedVersion + ' elegida'
      : status.Stage === 'available' && status.LatestVersion ? 'QuicNet ' + status.LatestVersion + ' disponible'
      : status.Stage === 'ready' && status.LatestVersion ? 'QuicNet ' + (status.PinnedVersion || status.LatestVersion) + ' está lista para instalar'
      : labels[status.Stage] || status.Stage;
    const title = document.getElementById('updateStatus');
    if (title.textContent !== headline) title.textContent = headline;
    message(failed ? failureMessage(status) : status.Stage === 'checking' ? 'Consultando el servidor de QuicNet…'
      : status.Stage === 'downloading' && !verifying(status) ? 'Puedes seguir usando QuicNet mientras se descarga.' : status.Message || '', failed);
    const technical = failed && failureState.advice ? failureState.detail : '';
    document.getElementById('updateErrorRow').hidden = !technical;
    document.getElementById('updateErrorDetail').textContent = technical;
    document.getElementById('updateExecutableRow').hidden = !status.ExecutablePath;
    document.getElementById('updateExecutable').textContent = status.ExecutablePath || '';
    document.getElementById('updateTechnical').hidden = !technical && !status.ExecutablePath;
  }
  function showError(error, title) {
    app.reportError?.(error, 'Actualizaciones');
    rememberFailure(error.message, null, title);
    if (!lastStatus) {
      document.getElementById('updateState').setAttribute('data-state', 'error');
      document.getElementById('updateStatus').textContent = failureState.title;
      message(error.message, true);
      return;
    }
    renderNotices(lastStatus);
    renderState(lastStatus);
    // Keep the available update visible if the connection or installer fails.
    if (announces(lastStatus)) document.getElementById('menuUpdateAnnouncement').textContent = error.message;
  }
  function renderPin(status) {
    const button = document.getElementById('updatePin');
    if (!button) return;
    const other = pinned(status) && status.PinnedBuild !== status.CurrentBuild;
    document.getElementById('updatePinTitle').textContent = pinned(status)
      ? 'Versión fijada: ' + status.PinnedVersion : 'Versión instalada: ' + status.CurrentVersion;
    document.getElementById('updatePinHelp').textContent = !pinned(status) ? 'Fíjala para seguir en ella aunque salgan otras.'
      : other ? 'Sigues en la ' + status.CurrentVersion + ' hasta que la instales. Nada se actualiza por su cuenta.'
      : 'No se descarga ni se instala nada por su cuenta.';
    button.textContent = pinned(status) ? 'Quitar fijación' : 'Fijar';
  }
  function versionRow(item, status) {
    const row = app.el('div', 'set-row'), copy = app.el('div', 'set-copy');
    const date = item.PublishedAt ? new Date(item.PublishedAt).toLocaleDateString(document.documentElement.lang || 'es', { dateStyle: 'medium' }) : '';
    const facts = [item.Build === status.CurrentBuild ? 'Instalada' : '', item.Build === status.PinnedBuild ? 'Fijada' : '',
      item.Channel === 'beta' ? 'Beta' : 'Estable', date, Math.round(item.Size / 1048576) + ' MB'];
    copy.append(app.el('strong', '', item.Version + ' · compilación ' + item.Build), app.el('small', '', facts.filter(Boolean).join(' · ')));
    if (item.Warning) copy.append(app.el('small', '', item.Warning));
    row.append(copy);
    if (item.Build !== status.PinnedBuild) {
      const button = app.button(item.Build === status.CurrentBuild ? 'Fijar' : 'Instalar', '', event => chooseVersion(item, event.currentTarget));
      button.setAttribute('aria-label', button.textContent + ' la versión ' + item.Version);
      button.dataset.selectable = String(item.Selectable);
      versionButtons.push(button);
      row.append(button);
    }
    app.setUnavailable?.(row, item.Blocked || '', item.Warning || '');
    return row;
  }
  function renderVersions(status) {
    const list = document.getElementById('updateVersionsList');
    if (!list) return;
    const versions = status.Versions;
    if (versions) versionsRequested = false;
    else if (document.getElementById('updateVersionsDetails').open && !versionsRequested && app.state.isWsConnected !== false) loadVersions();
    document.getElementById('updateVersionsMessage').textContent = !versions || versions.Loading ? 'Consultando las versiones publicadas…'
      : versions.Message || (versions.Items.length ? '' : 'No hay otras versiones publicadas que se puedan elegir.');
    // Rebuilt only when something changes, so that the focus stays put.
    const items = versions?.Items || [], key = JSON.stringify([items, status.CurrentBuild, status.PinnedBuild]);
    if (key === versionsKey) return;
    versionsKey = key;
    versionButtons = [];
    list.replaceChildren(...items.map(item => versionRow(item, status)));
  }
  function loadVersions() {
    versionsRequested = true;
    app.wsRequest('updates.versions').catch(error => showError(error, 'No se pudo leer la lista de versiones'));
  }
  async function changePin(command, data) {
    if (pinPending || actionPending || channelPending || automaticPending) return false;
    pinPending = true;
    if (lastStatus) renderNotices(lastStatus);
    let failure;
    try { await app.wsRequest(command, data); }
    catch (error) { failure = error; }
    finally {
      pinPending = false;
      if (lastStatus) renderNotices(lastStatus);
    }
    if (failure) showError(failure, 'No se pudo cambiar la versión fijada');
    return !failure;
  }
  async function chooseVersion(item, opener) {
    const current = lastStatus.CurrentBuild, older = item.Build < current;
    if (item.Build !== current) {
      const confirmed = await app.confirmAction({
        title: (older ? '¿Volver a la versión ' : '¿Instalar la versión ') + item.Version + '?',
        message: (item.Warning ? item.Warning + ' ' : '') + 'QuicNet se quedará en esa versión hasta que quites la fijación.',
        cancelLabel: 'Cancelar',
        confirmLabel: older ? 'Volver a esa versión' : 'Instalar',
        danger: older
      });
      if (!confirmed) return;
    }
    if (await changePin('updates.pin', { build: item.Build, confirmDowngrade: older }) && item.Build !== current)
      await runAction('install', opener);
  }
  // The update offered right after opening: it installs by itself unless the user says otherwise.
  let countdown, postponed = false;
  function closeCountdown() {
    const open = countdown;
    countdown = null;
    open?.dialog.close();
  }
  function renderCountdown(status) {
    const seconds = status.RestartInSeconds;
    if (!(seconds > 0)) { postponed = false; closeCountdown(); return; }
    if (postponed) return;
    if (!countdown) {
      const dialog = app.el('dialog', 'confirmation-dialog update-countdown');
      const heading = app.el('h2', '', 'Actualización disponible');
      const description = app.el('p', '', '');
      const timer = app.el('p', 'update-countdown-time', '');
      heading.id = 'updateCountdownTitle'; description.id = 'updateCountdownDescription'; timer.id = 'updateCountdownTime';
      dialog.setAttribute('aria-labelledby', heading.id);
      dialog.setAttribute('aria-describedby', description.id + ' ' + timer.id);
      const actions = app.el('div', 'dialog-actions');
      const later = app.button('Ahora no', '', () => dialog.close());
      later.autofocus = true;
      const now = app.button('Actualizar ya', 'primary', () => {
        closeCountdown();
        postponed = true;
        runAction('install');
      });
      actions.append(later, now);
      dialog.append(heading, description, timer, actions);
      // Escape and «Ahora no» reach here with the dialog still current; closing it from code does not.
      dialog.addEventListener('close', () => {
        dialog.remove();
        if (countdown?.dialog !== dialog) return;
        countdown = null;
        postponed = true;
        app.wsRequest('updates.postpone').catch(error => showError(error, 'No se pudo aplazar la actualización'));
      }, { once: true });
      document.body.append(dialog);
      dialog.showModal();
      countdown = { dialog, description, timer };
    }
    countdown.description.textContent = 'QuicNet ' + status.LatestVersion + ' ya está descargada. ' +
      (status.Platform === 'android-arm64' ? 'La aplicación se cerrará para instalarla.' : 'La aplicación se reiniciará para instalarla.');
    countdown.timer.textContent = 'Actualizando en ' + seconds + (seconds === 1 ? ' segundo' : ' segundos');
  }
  function render(status) {
      if (!status) return;
      renderCountdown(status);
      if (status.Stage !== 'error' && /inactividad/i.test(status.Message || ''))
        status = {...status,Message:'La actualización se instalará cuando dejes de usar QuicNet.'};
      if (status.Stage === 'error') rememberFailure(status.Message || labels.error,status.ErrorKind);
      else if (['current','ready','available','installing'].includes(status.Stage) &&
        (lastStatus?.Stage === 'error' || lastStatus?.Stage === 'checking' || lastStatus?.Stage === 'downloading' ||
         lastStatus?.Channel !== status.Channel || lastStatus?.LastCheck !== status.LastCheck)) clearFailure();
      lastStatus = status;
      document.getElementById('updateVersion').textContent = status.CurrentVersion + ' · compilación ' + status.CurrentBuild + (status.CurrentChannel === 'beta' ? ' · Beta' : '');
      document.getElementById('updateInstallResultRow').hidden = !status.LastInstallResult;
      document.getElementById('updateInstallResult').textContent = status.LastInstallResult || '';
      const channelSelect = document.getElementById('updateChannel');
      if (channelSelect && !channelPending) channelSelect.value = status.Channel || 'stable';
      const channelHelp = document.getElementById('updateChannelHelp');
      if (channelHelp) channelHelp.textContent = status.Channel === 'beta'
        ? 'Recibes las versiones de prueba y también las estables.'
        : status.CurrentChannel === 'beta'
          ? 'Solo versiones estables. Conservas la beta instalada hasta que salga una estable más reciente.' : 'Solo versiones estables.';
      renderState(status);
      document.getElementById('updateCheck').textContent = status.Stage === 'error' ? 'Reintentar' : 'Buscar ahora';
      if (!automaticPending) document.getElementById('updateAutomatic').checked = status.Automatic;
      document.getElementById('updateAutomaticHelp').textContent = status.Automatic
        ? 'Descarga las versiones nuevas y las instala cuando no estés usando QuicNet.'
        : 'QuicNet no buscará versiones nuevas ni mostrará avisos. Puedes buscarlas aquí cuando quieras.';
      const publishedChannel = status.LatestChannel || status.Channel;
      document.getElementById('updateLatestLabel').textContent = 'Última publicada en ' + (publishedChannel === 'beta' ? 'Beta' : 'Estable');
      document.getElementById('updateLatest').textContent = status.LatestVersion ? status.LatestVersion + ' · compilación ' + status.LatestBuild : '—';
      const locale = document.documentElement.lang || 'es';
      document.getElementById('updateLastCheck').textContent = status.LastCheck
        ? new Date(status.LastCheck).toLocaleString(locale, { dateStyle: 'medium', timeStyle: 'short' }) : 'Aún no comprobada';
      const progress = document.getElementById('updateProgress');
      progress.hidden = status.Stage !== 'downloading' || verifying(status);
      progress.value = status.Downloaded; progress.max = status.Total || 1;
      document.getElementById('updateProgressRow').hidden = progress.hidden;
      const percent = percentOf(status);
      document.getElementById('updateProgressText').textContent = percent === null ? '' : percent + ' %';
      document.getElementById('updateInstall').textContent = status.Platform === 'android-arm64' ? 'Instalar actualización' : 'Instalar y reiniciar';
      document.getElementById('updatePlatformHelp').textContent = status.Platform === 'android-arm64'
        ? 'Si Android pide confirmación, pulsa Instalar actualización.' : '';
      renderPin(status);
      renderVersions(status);
      renderNotices(status);
  }
  app.on('update_status', render);
  app.on('ws_status', data => {
    if (!data.connected) closeCountdown();
    if (lastStatus) renderNotices(lastStatus);
    if (!data.connected && !failureState) message('Reconectando con la aplicación…',false);
  });
  async function runAction(path, opener, forUser = false) {
    if (actionPending || channelPending || automaticPending || (lastStatus && busyStages.includes(lastStatus.Stage))) return;
    if (path === 'install' && failureState?.kind === 'verification') return;
    actionPending = true;
    if (lastStatus) renderNotices(lastStatus);
    document.getElementById('updateCheck').disabled = true;
    let failure, prompted = false;
    try {
      const data = forUser ? { forUser: true } : undefined;
      const status = await app.wsRequest('updates.' + path, data);
      if (path === 'install' && status?.ConfirmEndCalls) {
        prompted = true;
        const confirmed = await app.confirmAction({
          title: '¿Actualizar igualmente?',
          message: 'Hay una llamada en curso. Si continúas, QuicNet finalizará las llamadas cuando la actualización esté lista para instalar.',
          cancelLabel: 'Seguir en llamada',
          confirmLabel: 'Sí, actualizar',
          danger: true
        });
        if (confirmed) {
          const result = await app.wsRequest('updates.install', { ...data, endCalls: true });
          if (result?.ConfirmEndCalls) failure = new Error('Finaliza las llamadas para poder actualizar.');
        }
      }
    } catch (error) { failure = error; }
    finally {
      actionPending = false;
      if (lastStatus) {
        renderNotices(lastStatus);
      } else document.getElementById('updateCheck').disabled = app.state.isWsConnected === false;
      if (failure) showError(failure);
      if (prompted && opener?.isConnected && !opener.disabled) {
        const focusTarget = opener.id === 'menuUpdateInstall' && !document.getElementById('menuUpdateNotice').matches(':popover-open')
          ? document.getElementById('menuUpdateTrigger') : opener;
        focusTarget.focus({ preventScroll: true });
      }
    }
  }
  document.addEventListener('DOMContentLoaded', () => {
    document.getElementById('updateInstallForUser')?.addEventListener('click', async event => {
      const opener = event.currentTarget;
      const confirmed = await app.confirmAction({
        title: 'Instalar QuicNet para mi usuario',
        message: 'QuicNet instalará la actualización en tu carpeta personal y añadirá un acceso en el menú de aplicaciones.',
        cancelLabel: 'Cancelar',
        confirmLabel: 'Instalar y reiniciar'
      });
      if (confirmed) await runAction('install', opener, true);
    });
    for (const [id, path] of [['updateCheck', 'check'], ['updateInstall', 'install'],
      ...notices.map(prefix => [prefix + 'Install', 'install'])])
      document.getElementById(id)?.addEventListener('click', event => runAction(path, event?.currentTarget));
    document.getElementById('updatePin')?.addEventListener('click', () => {
      if (!lastStatus) return;
      if (pinned(lastStatus)) changePin('updates.unpin');
      else changePin('updates.pin', { build: lastStatus.CurrentBuild });
    });
    document.getElementById('updateVersionsDetails')?.addEventListener('toggle', event => {
      if (event.target.open) loadVersions();
    });
    document.getElementById('updateAutomatic')?.addEventListener('change', async event => {
      const checkbox = event.target, previous = lastStatus?.Automatic ?? !checkbox.checked;
      if (automaticPending) { checkbox.checked = previous; return; }
      const enabled = checkbox.checked;
      const feedback = document.getElementById('updateAutomaticFeedback');
      feedback.textContent = 'Guardando preferencia…';
      automaticPending = true; checkbox.disabled = true;
      if (lastStatus) renderNotices(lastStatus);
      let failure;
      try {
        await app.wsRequest('updates.automatic', { enabled });
        feedback.textContent = lastStatus?.Stage === 'installing'
          ? 'La instalación está en curso. El cambio se aplica a futuras actualizaciones.'
          : !enabled && lastStatus?.Stage === 'downloading'
            ? 'La descarga continuará. Podrás instalar la actualización cuando quieras.' : '';
      }
      catch (error) { checkbox.checked = lastStatus?.Automatic ?? previous; failure = error; feedback.textContent = ''; }
      finally {
        automaticPending = false;
        if (lastStatus) renderNotices(lastStatus);
        else checkbox.disabled = true;
      }
      if (failure) showError(failure, 'No se pudo guardar el cambio');
    });
    document.getElementById('updateChannel')?.addEventListener('change', async event => {
      const select = event.target;
      if (actionPending || channelPending || automaticPending || (lastStatus && busyStages.includes(lastStatus.Stage))) {
        select.value = lastStatus?.Channel || 'stable'; return;
      }
      channelPending = true;
      if (lastStatus) renderNotices(lastStatus);
      document.getElementById('updateCheck').disabled = true;
      let failure;
      try {
        await app.wsRequest('updates.channel', { channel: select.value });
      } catch (error) { select.value = lastStatus?.Channel || 'stable'; failure = error; }
      finally {
        channelPending = false;
        if (lastStatus) { select.value = lastStatus.Channel || 'stable'; renderNotices(lastStatus); }
      }
      if (failure) showError(failure, 'No se pudo cambiar el canal');
    });
    render(app.state.updates);
    if (!lastStatus) {
      document.getElementById('updateAutomatic').disabled = true;
      document.getElementById('updateChannel').disabled = true;
    }
  });
})();
