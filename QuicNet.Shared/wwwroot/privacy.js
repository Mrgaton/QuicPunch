(() => {
  const api = '/api/onboarding';
  const hasPending = state => state?.reportsPending || state?.wanDiscoveryPending || state?.torDiscoveryPending;
  const destinationText = destination => destination
    ? `Destino: ${destination}`
    : 'Esta instalación no tiene un destino de envío configurado.';

  if (!window.QP) {
    const back = document.getElementById('privacy-back');
    if (window.parent !== window) document.body.classList.add('privacy-notice-embedded');
    if (new URLSearchParams(location.search).get('from') === 'onboarding') back.href = '/onboarding.html?privacy=embedded';
    else if (window.parent !== window) {
      back.addEventListener('click', event => {
        event.preventDefault();
        window.parent.postMessage({type: 'quicnet-privacy-close'}, location.origin);
      });
    }
    fetch(api).then(response => {
      if (!response.ok) throw new Error();
      return response.json();
    }).then(state => {
      document.querySelector('[data-privacy-destination]').textContent = destinationText(state.reportingDestination);
    }).catch(() => {
      document.querySelector('[data-privacy-destination]').textContent = 'No se ha podido consultar el destino de esta instalación.';
    });
    return;
  }

  document.addEventListener('DOMContentLoaded', () => {
    const reporting = document.getElementById('sendErrorReports');
    const reportingStatus = document.getElementById('errorReportingStatus');
    const review = document.getElementById('privacyReview');
    const dialog = document.getElementById('privacyOverlay');
    const frame = document.getElementById('privacyOverlayContent');
    const firstUrl = new URL(location.href);
    const firstHome = firstUrl.pathname === '/' && !firstUrl.searchParams.has('privacy-later');
    let autoOpened = false;
    let opener;
    let frameSize;
    let saving = false;
    let state;

    function render(message) {
      for (const target of document.querySelectorAll('[data-privacy-destination]'))
        target.textContent = destinationText(state.reportingDestination);
      reporting.disabled = !state.reportingDestination && state.sendErrorReports !== true;
      reporting.checked = state.sendErrorReports === true;
      reportingStatus.textContent = message ?? (state.sendErrorReports == null && state.reportingDestination
        ? 'Elección pendiente. Los informes están desactivados.'
        : reporting.checked && state.soloTor ? 'Envío en pausa en modo Solo Tor.' : '');
      review.hidden = !hasPending(state);
    }

    async function refresh() {
      try {
        state = await QP.api(api);
        if (!saving) render();
        maybeOpen();
      } catch {
        if (!state) reportingStatus.textContent = 'No se han podido consultar las preferencias de privacidad.';
      }
    }

    function open(url, title) {
      if (dialog.open) return;
      opener = document.activeElement;
      frame.title = title;
      frame.height = '300';
      frame.src = url;
      dialog.showModal();
    }

    function maybeOpen() {
      if (!firstHome || autoOpened || !hasPending(state) || location.pathname !== '/' || document.hidden) return;
      if (firstUrl.searchParams.has('background') && !document.hasFocus()) return;
      autoOpened = true;
      open('/onboarding.html?privacy=embedded', 'Novedades de privacidad');
    }

    reporting.addEventListener('click', event => { if (saving) event.preventDefault(); });
    reporting.addEventListener('change', async () => {
      const enabled = reporting.checked;
      saving = true;
      reporting.setAttribute('aria-disabled', 'true');
      reportingStatus.textContent = 'Guardando…';
      try {
        await QP.api('/api/app/error-reporting', {
          method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({enabled})
        });
        state = await QP.api(api);
        render(enabled
          ? state.soloTor ? 'Preferencia guardada. Envío en pausa en modo Solo Tor.' : 'Envío automático activado.'
          : 'Envío automático desactivado.');
        QP.requestSync();
      } catch (error) {
        render('No se ha podido confirmar el cambio. ' + error.message);
      } finally {
        saving = false;
        reporting.removeAttribute('aria-disabled');
      }
    });

    review.addEventListener('click', () => open('/onboarding.html?privacy=embedded', 'Novedades de privacidad'));
    for (const link of document.querySelectorAll('[data-privacy-page]')) {
      link.addEventListener('click', event => {
        if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        open(link.href, 'Aviso de privacidad');
      });
    }
    document.getElementById('closePrivacyOverlay').addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => {
      frameSize?.disconnect();
      frame.removeAttribute('src');
      opener?.focus({preventScroll: true});
      refresh();
    });
    frame.addEventListener('load', () => {
      frameSize?.disconnect();
      const content = frame.contentDocument?.querySelector('main');
      if (!dialog.open || !content) return;
      frameSize = new ResizeObserver(() => {
        frame.height = Math.ceil(content.getBoundingClientRect().height);
      });
      frameSize.observe(content);
    });
    window.addEventListener('message', event => {
      if (event.origin === location.origin && event.source === frame.contentWindow && event.data?.type === 'quicnet-privacy-close')
        dialog.close();
    });
    QP.on('settings_section_changed', ({section}) => { if (section === 'privacy') refresh(); });
    document.addEventListener('visibilitychange', maybeOpen);
    window.addEventListener('focus', maybeOpen);
    refresh();
  });
})();
