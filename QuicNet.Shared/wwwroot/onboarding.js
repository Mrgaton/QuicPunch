(() => {
  const byId = id => document.getElementById(id);
  const panel = document.querySelector('.onboarding');
  const form = document.querySelector('.onboarding-form');
  const stages = [...form.querySelectorAll('.onboarding-stage:not(.onboarding-privacy-stage, .onboarding-upgrade)')];
  const steps = [...document.querySelectorAll('.onboarding-steps li')];
  const selection = form.querySelector('.onboarding-modes');
  const errorBox = form.querySelector('.onboarding-error');
  const next = byId('onboarding-next');
  const back = byId('onboarding-back');
  const reload = byId('onboarding-reload');
  const displayName = byId('onboarding-display-name');
  const notice = byId('onboarding-privacy-notice');
  const actions = byId('onboarding-choice-actions');
  const enable = byId('onboarding-enable');
  const decline = byId('onboarding-decline');
  const upgrade = byId('onboarding-upgrade');
  const upgradeContinue = byId('onboarding-upgrade-continue');
  const upgradeExit = byId('onboarding-upgrade-exit');
  const privacySteps = [
    {pending: 'reportsPending', id: 'privacy-reports', key: 'sendErrorReports',
      enable: 'Activar informes y continuar', decline: 'Continuar sin informes'},
    {pending: 'wanDiscoveryPending', id: 'privacy-wan', key: 'wanDiscovery',
      enable: 'Activar descubrimiento WAN', decline: 'Continuar sin descubrimiento WAN'},
    {pending: 'torDiscoveryPending', id: 'privacy-tor', key: 'torDiscovery',
      enable: 'Revisar descubrimiento Tor', decline: 'Continuar sin descubrimiento Tor'}
  ];
  const embedded = window.parent !== window;
  const returnUrl = new URLSearchParams(location.search).get('privacy') === 'settings'
    ? '/settings.html?section=privacy' : '/?privacy-later=1';
  if (embedded) panel.classList.add('onboarding-embedded');
  let privacyStep;

  const startup = byId('onboarding-startup');
  const background = byId('onboarding-background');
  const modeNames = { wan: 'WAN', tor: 'Solo Tor' };
  const chosenMode = () => form.querySelector('input[name="mode"]:checked')?.value;
  if (window.__qp_is_android) {
    byId('onboarding-startup-help').textContent = 'Activa QuicNet después de reiniciar y desbloquear el dispositivo.';
  }
  let step = 0;
  let settings;
  let saving = false;

  function showError(message = '') {
    errorBox.textContent = message;
    errorBox.hidden = !message;
  }

  async function request(options) {
    const response = await fetch('/api/onboarding', options);
    if (!response.ok) {
      const body = await response.json().catch(() => null);
      throw new Error(body?.error || 'QuicNet no está disponible. Inténtalo de nuevo.');
    }
    return response.json();
  }

  function updatePreview() {
    const tor = chosenMode() === 'tor';
    const name = tor ? settings.torName : displayName.value.trim() || settings.deviceName;
    byId('onboarding-display-preview').textContent = name;
    byId('onboarding-identity-label').textContent = tor ? 'Tu seudónimo en Tor' : 'Tu nombre en WAN';
    byId('onboarding-initials').textContent = tor ? 'T' : Array.from(name).slice(0, 2).join('').toUpperCase();
  }

  function showStep(index, focus = true) {
    step = index;
    stages.forEach((stage, i) => {
      stage.hidden = i !== step;
      stage.classList.toggle('is-entering', i === step && focus);
    });
    steps.forEach((item, i) => {
      if (i === step || (step === 3 && i === 2)) item.setAttribute('aria-current', 'step');
      else item.removeAttribute('aria-current');
    });
    panel.dataset.onboardingPalette = step === 0 ? 'wan' : (settings.saved ? settings.mode : chosenMode());
    back.hidden = step === 0 || step === 3;
    next.textContent = step === 3 ? 'Reintentar arranque' : step === 2 ? 'Terminar y conectar' : 'Continuar';
    next.disabled = !settings || (step === 0 && !chosenMode());
    if (step === 1) updatePreview();
    if (step === 2) byId('onboarding-summary-mode').textContent = modeNames[chosenMode()];
    if (focus) stages[step].querySelector('h1').focus();
  }

  async function load() {
    reload.hidden = true;
    showError();
    try {
      settings = await request();
      if (!settings.required) showPrivacy();
      else if (settings.previousProfile) showUpgrade();
      else showSetup(!!settings.saved);
      // Only a screen the user can act on proves that an update started correctly.
      if (!embedded) void window.__qp_confirmUpdateStartup?.().catch(() => {});
    } catch (error) {
      showError(error.message);
      reload.hidden = false;
      reload.focus();
    }
  }

  function showUpgrade() {
    const android = window.__qp_is_android;
    document.title = 'Cambios importantes · QuicNet';
    panel.classList.add('onboarding-review');
    byId('onboarding-steps').hidden = true;
    stages.forEach(stage => { stage.hidden = true; });
    back.hidden = next.hidden = true;
    byId('onboarding-upgrade-android').hidden = !android;
    byId('onboarding-upgrade-desktop').hidden = byId('onboarding-upgrade-location').hidden = !!android;
    if (android) byId('onboarding-upgrade-advice-title').textContent = 'Tus datos anteriores no se han borrado';
    else {
      byId('onboarding-upgrade-path').textContent = settings.previousProfile;
      byId('onboarding-upgrade-version').hidden = !settings.previousVersion;
      byId('onboarding-upgrade-executable').textContent = settings.previousVersion || '';
    }
    upgradeExit.hidden = !!android;
    upgradeContinue.hidden = upgrade.hidden = false;
    upgrade.querySelector('h1').focus();
  }

  function showSetup(focus) {
    document.title = 'Configuración inicial · QuicNet';
    panel.classList.remove('onboarding-review');
    upgrade.hidden = upgradeContinue.hidden = upgradeExit.hidden = true;
    byId('onboarding-steps').hidden = next.hidden = false;
    displayName.value = settings.displayName || '';
    displayName.placeholder = settings.deviceName;
    startup.checked = settings.startWithSystem;
    background.checked = settings.runInBackground;
    startup.disabled = !settings.startupSupported;
    byId('onboarding-no-startup').hidden = settings.startupSupported;
    selection.disabled = false;
    const imported = !settings.saved && form.querySelector(`input[name="mode"][value="${settings.mode}"]`);
    if (imported) imported.checked = true;
    showStep(settings.saved ? 3 : 0, focus);
  }

  upgradeContinue.addEventListener('click', async () => {
    saving = upgradeContinue.disabled = upgradeExit.disabled = true;
    showError();
    upgradeContinue.textContent = 'Guardando…';
    try {
      settings = await request({
        method: 'POST',
        headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({reviewPreviousProfile: true})
      });
      if (settings.required) showSetup(true);
      else showPrivacy();
    } catch (error) {
      showError(error.message);
    } finally {
      saving = upgradeContinue.disabled = upgradeExit.disabled = false;
      upgradeContinue.textContent = 'Configurar perfil nuevo';
      if (!upgradeContinue.hidden) upgradeContinue.focus();
    }
  });

  upgradeExit.addEventListener('click', async () => {
    upgradeContinue.disabled = upgradeExit.disabled = true;
    showError();
    try {
      const response = await fetch('/api/shutdown', {method: 'POST'});
      if (!response.ok) throw new Error();
      upgradeExit.textContent = 'Cerrando QuicNet…';
    } catch {
      showError('Cierra la ventana de QuicNet para revisar tus datos anteriores.');
      upgradeContinue.disabled = upgradeExit.disabled = false;
      upgradeExit.focus();
    }
  });

  function leavePrivacy() {
    if (embedded) window.parent.postMessage({type: 'quicnet-privacy-close'}, location.origin);
    else location.replace(returnUrl);
  }

  function showPrivacy() {
    if (privacyStep) byId(privacyStep.id).hidden = true;
    privacyStep = privacySteps.find(candidate => settings[candidate.pending]);
    if (!privacyStep) { leavePrivacy(); return; }

    document.title = 'Novedades de privacidad · QuicNet';
    panel.classList.add('onboarding-privacy');
    byId('onboarding-steps').hidden = true;
    stages.forEach(stage => { stage.hidden = true; });
    next.hidden = true;
    back.hidden = true;
    notice.hidden = false;
    actions.hidden = false;
    const destination = settings.reportingDestination;
    byId('privacy-report-unavailable').hidden = !!destination;
    byId('privacy-report-tor').hidden = !settings.soloTor;
    enable.textContent = privacyStep.enable;
    decline.textContent = privacyStep.decline;
    enable.disabled = privacyStep.key === 'sendErrorReports' && !destination;
    decline.disabled = false;

    const stage = byId(privacyStep.id);
    stage.hidden = false;
    stage.querySelector('h1').focus();
  }

  async function choosePrivacy(enabled) {
    if (!privacyStep || saving) return;
    const choice = privacyStep;
    const button = enabled ? enable : decline;
    const acknowledgeTor = enabled && choice.key === 'torDiscovery';
    saving = true;
    showError();
    try {
      if (acknowledgeTor) {
        const host = window.frameElement?.id === 'privacyOverlayContent' ? window.parent : window;
        const accepted = await host.confirmTorDiscoveryRisk();
        button.focus({preventScroll: true});
        if (!accepted) return;
      }
      actions.setAttribute('aria-busy', 'true');
      const response = await request({
        method: 'POST',
        headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({
          privacyVersion: settings.privacyVersion,
          [choice.key]: enabled,
          ...(acknowledgeTor && {acknowledgeTorPrivacyRisk: true})
        })
      });
      settings = response;
      showPrivacy();
    } catch (error) {
      showError(error.message);
      button.focus();
    } finally {
      saving = false;
      actions.removeAttribute('aria-busy');
    }
  }

  enable.addEventListener('click', () => void choosePrivacy(true));
  decline.addEventListener('click', () => void choosePrivacy(false));
  byId('onboarding-later').addEventListener('click', leavePrivacy);
  document.addEventListener('keydown', event => {
    if (event.key === 'Escape' && privacyStep && !event.defaultPrevented && !document.querySelector('dialog[open]')) leavePrivacy();
  });

  selection.addEventListener('change', () => { next.disabled = !chosenMode(); });
  displayName.addEventListener('input', updatePreview);
  back.addEventListener('click', () => { showError(); showStep(step - 1); });
  reload.addEventListener('click', load);
  form.addEventListener('submit', async event => {
    event.preventDefault();
    if (!settings?.required || settings.previousProfile || saving || (step === 0 && !chosenMode())) return;
    showError();
    if (step < 2) {
      showStep(step + 1);
      return;
    }

    saving = next.disabled = back.disabled = true;
    startup.disabled = background.disabled = true;
    next.textContent = 'Iniciando QuicNet…';
    try {
      await request({
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          mode: chosenMode(), displayName: displayName.value, approveIdentity: !!settings.identityPending,
          startWithSystem: startup.checked, runInBackground: background.checked
        })
      });
      location.replace('/');
    } catch (error) {
      try {
        const latest = await request();
        if (!latest.required) { location.replace('/'); return; }
        if (latest.saved) { settings = latest; showStep(3); }
      } catch { /* Keep the form available if the local server cannot be reached. */ }
      saving = back.disabled = next.disabled = background.disabled = false;
      startup.disabled = !settings.startupSupported;
      next.textContent = step === 3 ? 'Reintentar arranque' : 'Terminar y conectar';
      showError(error.message);
    }
  });

  load();
})();
