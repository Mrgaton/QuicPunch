(() => {
  const {fmtBytes, formatDuration, formatPorts, parsePorts} = QuicNetUiValues;
  const toastHost = document.createElement('div');
  toastHost.className = 'toast-host';

  const ROUTES = window.QuicNetRoutes;

  const PAGE_TITLES = {
    dashboard: 'Inicio · QuicNet',
    chat: 'Mensajes · QuicNet',
    voice: 'Llamadas · QuicNet',
    vpn: 'Red privada · QuicNet',
    speedtest: 'Velocidad · QuicNet',
    watch: 'Enlace anterior · QuicNet',
    'virtual-disk': 'Disco virtual · QuicNet',
    settings: 'Ajustes · QuicNet'
  };

  const PAGE_URLS = {
    dashboard: '/',
    chat: '/chat.html',
    voice: '/call.html',
    vpn: '/vpn.html',
    speedtest: '/speedtest.html',
    watch: '/watch.html',
    'virtual-disk': '/virtual-disk.html',
    settings: '/settings.html'
  };

  let currentPage = 'dashboard';
  let currentUrl;
  const eventListeners = new Map();
  const loadedRouteScripts = new Set();
  let activeSocket = null;
  let isConnected = false;
  let reconnectTimer = null, reconnectAttempt = 0, requestId = 0, statusRequest = null, leaving = false;
  let liveRequest = null, liveRequestId = 0, liveStatus = null;
  const pendingRequests = new Map();
  let statusVersion = 0;
  const state = {
    status: null,
    updates: null,
    get isWsConnected() { return isConnected; }
  };

  function reportError(error, context = 'Aplicación', level = 'error') {
    if (window.QuicNetDiagnostics) window.QuicNetDiagnostics.report(error, context, level);
    else console[level === 'warn' ? 'warn' : 'error'](context, error);
  }

  function on(event, callback) {
    if (!eventListeners.has(event)) eventListeners.set(event, new Set());
    eventListeners.get(event).add(callback);
    return () => off(event, callback);
  }

  function off(event, callback) {
    if (eventListeners.has(event)) {
      eventListeners.get(event).delete(callback);
    }
  }

  function emit(event, data) {
    if (eventListeners.has(event)) {
      for (const cb of eventListeners.get(event)) {
        try { cb(data); } catch (err) { reportError(err, 'Evento ' + event); }
      }
    }
  }

  function getPageFromUrl(url = location.pathname) {
    const clean = String(url || '').split('?')[0].toLowerCase();
    return ROUTES[clean] || 'dashboard';
  }

  function chatListUrl(url) {
    const route = new URL(url, location.origin);
    if (!route.searchParams.has('peer')) return null;
    route.searchParams.delete('peer');
    return route.pathname + route.search;
  }

  function loadRouteScripts(page) {
    const routes = document.getElementById('route-scripts')?.content;
    for (const template of routes?.querySelectorAll('script[data-view]') ?? []) {
      if (template.dataset.view !== page || loadedRouteScripts.has(template.src)) continue;
      const src = template.src;
      loadedRouteScripts.add(src);
      const script = document.createElement('script');
      script.src = src;
      script.addEventListener('error', () => {
        loadedRouteScripts.delete(src);
        script.remove();
        if (currentPage === page) toast('No se pudo cargar esta herramienta. Vuelve a abrirla para reintentar.', 'error');
      }, { once: true });
      document.head.appendChild(script);
    }
  }

  function navigate(targetPageOrUrl, targetUrl = null, pushState = true) {
    let page = targetPageOrUrl;
    let url = targetUrl;

    if (typeof targetPageOrUrl === 'string' && targetPageOrUrl.startsWith('/')) {
      page = getPageFromUrl(targetPageOrUrl);
      url = targetPageOrUrl;
    } else if (!url) {
      url = PAGE_URLS[page] || '/';
    }

    const draft = document.getElementById('feedbackMessage');
    const resumeFeedback = pushState && currentPage && currentPage !== 'settings' &&
      page === 'settings' && url === PAGE_URLS.settings &&
      document.getElementById('settingsCategory')?.value === 'feedback' && draft?.value.trim();
    if (resumeFeedback) url += '?section=feedback';

    if (pushState && (location.pathname + location.search) !== url) {
      try {
        const listUrl = page === 'chat' && chatListUrl(url);
        if (listUrl) {
          if (currentPage === 'chat' && history.state?.chatConversation) {
            history.replaceState({ page, chatConversation: true }, '', url);
          } else {
            if (location.pathname + location.search !== listUrl) history.pushState({ page }, '', listUrl);
            history.pushState({ page, chatConversation: true }, '', url);
          }
        } else {
          history.pushState({ page }, '', url);
        }
      } catch (e) { }
    }

    currentPage = page;
    currentUrl = url;
    document.body.dataset.page = page;
    document.title = PAGE_TITLES[page] || 'QuicPunch';
    loadRouteScripts(page);

    // Update nav links active state
    document.querySelectorAll('a.nav-link[data-page]').forEach(link => {
      link.classList.toggle('active', link.dataset.page === page);
      if (link.dataset.page === page) link.setAttribute('aria-current', 'page');
      else link.removeAttribute('aria-current');
    });

    // Toggle SPA views visibility
    document.querySelectorAll('.spa-view').forEach(view => {
      const viewPage = view.id.replace('view-', '');
      if (viewPage === page) {
        view.classList.remove('hidden');
      } else {
        view.classList.add('hidden');
      }
    });

    emit('view_changed', { page, url });
    if (pushState) {
      window.scrollTo({ top: 0, behavior: 'instant' });
      const headings = document.querySelectorAll(`#view-${page} h1, #view-${page} .dm-head strong`);
      const heading = [...headings].find(element => element.checkVisibility());
      if (resumeFeedback) {
        draft.focus({ preventScroll: true });
        draft.scrollIntoView({ block: 'nearest' });
      } else if (heading) { heading.tabIndex = -1; heading.focus({ preventScroll: true }); }
    }
  }

  // On narrow screens data tables render as stacked cards (app.css). Each cell
  // carries its column header in data-label so the card can show "Label: value".
  // Rows are rebuilt by every view's renderer, so label them as they appear.
  function labelTableCells(table) {
    const headers = [...table.querySelectorAll('thead th')].map(th => th.textContent.trim());
    if (!headers.length) return;
    for (const row of table.querySelectorAll('tbody tr')) {
      let column = 0;
      for (const cell of row.cells) {
        const span = cell.colSpan || 1;
        if (span >= headers.length) cell.dataset.fullRow = '';
        else if (!cell.dataset.label && headers[column]) cell.dataset.label = headers[column];
        column += span;
      }
    }
  }

  function observeTableLabels() {
    let queued = false;
    const dirtyTables = new Set();
    const relabel = () => {
      queued = false;
      for (const table of dirtyTables) if (table.isConnected) labelTableCells(table);
      dirtyTables.clear();
    };
    document.querySelectorAll('table.data-table').forEach(labelTableCells);
    new MutationObserver(mutations => {
      for (const mutation of mutations) {
        const table = mutation.target.closest?.('table.data-table');
        if (table) dirtyTables.add(table);
        for (const node of mutation.addedNodes) {
          if (node.matches?.('table.data-table')) dirtyTables.add(node);
          node.querySelectorAll?.('table.data-table').forEach(table => dirtyTables.add(table));
        }
      }
      if (dirtyTables.size && !queued) { queued = true; requestAnimationFrame(relabel); }
    }).observe(document.getElementById('spaContainer') || document.body, { childList: true, subtree: true });
  }

  document.addEventListener('DOMContentLoaded', () => {
    document.body.appendChild(toastHost);
    const navigation = document.querySelector('.nav-wrap');
    if (navigation) {
      const sideLayout = matchMedia('(min-width: 681px)');
      const preferenceKey = 'quicnet.navExpanded';
      let prefersExpanded = false;
      let previewExpanded = false;
      let previewTimer;
      try { prefersExpanded = localStorage.getItem(preferenceKey) === 'true'; } catch {}
      const isFolded = () => sideLayout.matches && !prefersExpanded && !previewExpanded;

      const toggle = button('', 'nav-collapse-toggle', () => {
        clearTimeout(previewTimer);
        prefersExpanded = !prefersExpanded;
        previewExpanded = false;
        updateNavigation();
        try { localStorage.setItem(preferenceKey, String(prefersExpanded)); } catch {}
      });
      toggle.id = 'navCollapseBtn'; toggle.type = 'button';
      toggle.innerHTML = '<svg class="icon ui-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#ui-icon-sidebar"/></svg>';
      toggle.setAttribute('aria-controls', 'primaryNavigation');
      navigation.querySelector('.nav').id = 'primaryNavigation';
      const navHint = el('span', 'nav-keyboard-hint');
      navHint.hidden = true;
      navHint.setAttribute('aria-hidden', 'true');
      document.body.append(navHint);
      const updateNavigation = () => {
        navHint.hidden = true;
        const folded = isFolded();
        document.body.classList.toggle('nav-collapsed', folded);
        document.body.classList.toggle('nav-peek', previewExpanded);
        const label = prefersExpanded ? 'Contraer menú' : previewExpanded ? 'Fijar menú abierto' : 'Ampliar menú';
        toggle.setAttribute('aria-label', label);
        toggle.setAttribute('aria-expanded', String(!folded));
        toggle.title = label;
      };
      const closePreview = () => {
        clearTimeout(previewTimer);
        if (!previewExpanded) return;
        previewExpanded = false;
        updateNavigation();
      };
      sideLayout.addEventListener('change', () => {
        closePreview();
        updateNavigation();
      });
      navigation.addEventListener('pointerenter', event => {
        if (event.pointerType !== 'mouse' || !sideLayout.matches || prefersExpanded) return;
        clearTimeout(previewTimer);
        if (previewExpanded) return;
        previewTimer = setTimeout(() => {
          if (document.querySelector('dialog[open]')) return;
          previewExpanded = true;
          updateNavigation();
        }, 160);
      });
      navigation.addEventListener('pointerleave', event => {
        if (event.pointerType !== 'mouse') return;
        clearTimeout(previewTimer);
        if (previewExpanded) previewTimer = setTimeout(closePreview, 140);
      });
      document.addEventListener('keydown', event => {
        if (event.key === 'Escape' && !document.querySelector('dialog[open]')) closePreview();
      });
      navigation.addEventListener('focusin', event => {
        const link = event.target.closest('.nav-link');
        if (!isFolded() || !link?.matches(':focus-visible')) return;
        const {right, top, height} = link.getBoundingClientRect();
        navHint.textContent = link.getAttribute('aria-label');
        navHint.style.left = `${right + 10}px`;
        navHint.style.top = `${top + height / 2}px`;
        navHint.hidden = false;
      });
      for (const event of ['focusout', 'scroll']) navigation.addEventListener(event, () => { navHint.hidden = true; });
      updateNavigation();
      navigation.querySelector('.brand')?.after(toggle);
      navigation.querySelectorAll('.nav-link').forEach(link => { link.title = link.querySelector('.nav-label')?.textContent || ''; link.setAttribute('aria-label', link.title); });
    }
    observeTableLabels();

    // Intercept navigation clicks
    document.addEventListener('click', e => {
      const a = e.target.closest('a');
      if (!a) return;
      if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || a.target === '_blank' || a.hasAttribute('download')) return;

      const rawHref = (a.getAttribute('href') || '').trim();
      if (rawHref.startsWith('#')) return;
      if (rawHref.startsWith('file:') || rawHref.startsWith('file:///')) {
        e.preventDefault();
        toast('El navegador no permite abrir enlaces locales file:/// directamente. Usa los botones de carpeta.', 'warn');
        return;
      }

      let href = '';
      try {
        href = a.href || rawHref;
      } catch {
        href = rawHref;
      }

      if (!href || href.startsWith('file:')) return;

      try {
        const url = new URL(href, location.origin);
        if (url.origin === location.origin) {
          const path = url.pathname.toLowerCase();
          if (ROUTES[path] || a.dataset.page) {
            e.preventDefault();
            const targetPage = a.dataset.page || ROUTES[path];
            if (targetPage === 'chat' && targetPage === currentPage && a.classList.contains('nav-link') &&
                new URLSearchParams(location.search).has('peer') && !url.searchParams.has('peer')) {
              if (window.matchMedia('(max-width: 680px)').matches) window.QP?.backToChatList?.();
              return;
            }
            if (targetPage === currentPage && a.classList.contains('nav-link'))
              emit('nav_reselected', { page: targetPage });
            navigate(targetPage, url.pathname + url.search);
          }
        }
      } catch { }
    });

    window.addEventListener('popstate', () => {
      const page = getPageFromUrl(location.pathname);
      const url = location.pathname + location.search;
      if (page !== 'chat' || currentPage !== 'chat' || url !== currentUrl) navigate(page, url, false);
      if (page === 'chat') emit('chat_history_changed', history.state);
    });

    // Generic subtab click handler for progressive disclosure
    document.addEventListener('click', e => {
      const btn = e.target.closest('.subtab-btn[data-subtab]');
      if (!btn) return;
      const group = btn.dataset.group;
      const targetId = btn.dataset.subtab;
      if (!group || !targetId) return;

      document.querySelectorAll(`.subtab-btn[data-group="${group}"]`).forEach(b => {
        b.classList.toggle('active', b === btn);
        b.setAttribute('aria-pressed', String(b === btn));
      });

      document.querySelectorAll(`[data-group-target="${group}"]`).forEach(target => {
        if (target.id === targetId) {
          target.classList.remove('hidden');
        } else {
          target.classList.add('hidden');
        }
      });
    });

    // Initial SPA route setup
    const initialPage = getPageFromUrl(location.pathname);
    const initialUrl = location.pathname + location.search;
    const listUrl = initialPage === 'chat' && chatListUrl(initialUrl);
    if (listUrl && !history.state?.chatConversation) {
      history.replaceState({ page: initialPage }, '', listUrl);
      history.pushState({ page: initialPage, chatConversation: true }, '', initialUrl);
    }
    navigate(initialPage, initialUrl, false);

    if (typeof window.__qp_confirmUpdateStartup === 'function') {
      let confirming = false;
      const stop = on('ws_status', async ({ connected }) => {
        if (!connected || confirming) return;
        confirming = true;
        try {
          await wsRequest('status.get');
          await window.__qp_confirmUpdateStartup();
          stop();
        } catch {
          confirming = false;
        }
      });
    }

    initWebSocket();
    loadCapabilities();

    const desktop = window.external;
    if (typeof desktop?.receiveMessage === 'function' && typeof desktop.sendMessage === 'function') {
      const navigatePrefix = 'quicnet:navigate:';
      desktop.receiveMessage(message => {
        if (typeof message !== 'string' || !message.startsWith(navigatePrefix)) return;
        let target;
        try { target = new URL(message.slice(navigatePrefix.length), location.origin); } catch { return; }
        if (target.origin === location.origin && target.hash.startsWith('#invite=')) {
          window.QP?.offerInvitation?.(target.hash);
          return;
        }
        const path = target.pathname.toLowerCase();
        if (target.origin === location.origin && Object.hasOwn(ROUTES, path))
          navigate(ROUTES[path], target.pathname + target.search + target.hash);
      });
      window.addEventListener('pagehide', () => desktop.sendMessage('quicnet:navigation:loading'));
      desktop.sendMessage('quicnet:navigation:ready');
    }
  });

  let capabilities = window.__qp_capabilities || null;

  async function loadCapabilities() {
    try {
      if (!capabilities) {
        const res = await api('/api/capabilities');
        if (res && res.capabilities) capabilities = res;
      }
      applyCapabilities(capabilities);
    } catch (e) {
      console.warn('Could not load capabilities:', e);
    }
  }

  function applyCapabilities(caps) {
    if (!caps || !caps.capabilities) return;
    const isAndroid = caps.platform === 'android' || /Android/i.test(navigator.userAgent);
    document.documentElement.classList.toggle('platform-android', isAndroid);
    document.documentElement.classList.toggle('platform-desktop', !isAndroid);
    document.body.classList.toggle('platform-android', isAndroid);
    document.body.classList.toggle('platform-desktop', !isAndroid);

    const c = caps.capabilities;
    document.querySelectorAll('[data-workspace-tool]').forEach(link => {
      link.hidden = c[link.dataset.page]?.available === false;
    });
    // Render status banners on views with available === false
    ['dashboard', 'chat', 'voice', 'vpn', 'speedtest', 'virtual-disk'].forEach(page => {
      const capKey = page === 'dashboard' ? 'peers' : page;
      const cap = c[capKey];
      const view = document.getElementById(`view-${page}`);
      if (view && cap && !cap.available) {
        let banner = view.querySelector('.capability-pending-banner');
        if (!banner) {
          banner = document.createElement('div');
          banner.className = 'capability-pending-banner';
          const target = view.querySelector('.workspace') || view.firstElementChild;
          if (target) target.insertBefore(banner, target.firstElementChild);
        }
        banner.replaceChildren(el('strong', 'cap-banner-badge', 'Función no disponible'), el('p', 'cap-banner-msg', cap.reason || 'Esta función no está disponible en este dispositivo.'));
      }
    });
  }

  function rejectPendingRequests() {
    for (const pending of pendingRequests.values()) {
      clearTimeout(pending.timer);
      pending.reject(Object.assign(new Error('Se perdió la conexión con QuicNet. Comprueba el estado antes de reintentar.'), { disconnected: true }));
    }
    pendingRequests.clear();
  }

  // pagehide only runs after navigation is committed; beforeunload can be cancelled.
  window.addEventListener('pagehide', event => {
    leaving = true;
    clearTimeout(reconnectTimer); reconnectTimer = null;
    const socket = activeSocket; activeSocket = null;
    isConnected = false; liveRequest = null;
    window.QuicNetDiagnostics?.setTransport(null);
    rejectPendingRequests();
    try { socket?.close(); } catch {}
    // A cached page is suspended, not closed. It will reconnect on pageshow.
    if (event.persisted) return;
    try {
      const csrfParam = window.__qp_csrf ? `?csrf=${encodeURIComponent(window.__qp_csrf)}` : '';
      const path = '/api/client-closing' + csrfParam;
      if (!navigator.sendBeacon?.(path)) {
        fetch(path, { method: 'POST', keepalive: true }).catch(() => {});
      }
    } catch (e) { }
  });

  window.addEventListener('pageshow', event => {
    if (!event.persisted) return;
    leaving = false;
    initWebSocket();
  });

  function wsRequest(command, data = {}) {
    const rejected = (message, disconnected = false) => { const error = Object.assign(new Error(message), { disconnected }); reportError(error, 'WebSocket ' + command, 'warn'); return Promise.reject(error); };
    if (!isConnected || activeSocket?.readyState !== WebSocket.OPEN) return rejected('Reconectando con QuicNet. Inténtalo de nuevo en unos segundos.', true);
    if (pendingRequests.size >= 64) return rejected('Hay demasiadas operaciones pendientes.');
    const id = String(++requestId);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { pendingRequests.delete(id); const error = new Error('La aplicación no respondió a tiempo.'); reportError(error, 'WebSocket ' + command); reject(error); }, 15000);
      pendingRequests.set(id, { resolve, reject, timer, command });
      try { activeSocket.send(JSON.stringify({ type: 'request', id, command, data })); }
      catch (error) { clearTimeout(timer); pendingRequests.delete(id); reportError(error, 'Enviar WebSocket ' + command); reject(error); }
    });
  }

  // For what is replaced by the next message, such as a position: there is no answer. False when nobody received it.
  function wsNotify(type, data) {
    if (!isConnected || activeSocket?.readyState !== WebSocket.OPEN) return false;
    try { activeSocket.send(JSON.stringify({ type, data })); return true; }
    catch { return false; }
  }

  function receiveStatus(status) {
    statusVersion++;
    state.status = status;
    if (!document.hidden) emit('status_updated', status);
  }

  function receiveUpdate(status) {
    if (!status || !Number.isFinite(status.CurrentBuild)) return;
    if (state.updates && (status.Revision ?? 0) < (state.updates.Revision ?? 0)) return;
    state.updates = status;
    if (!document.hidden) emit('update_status', status);
  }

  function requestLiveUpdates(refresh) {
    if (document.hidden || activeSocket?.readyState !== WebSocket.OPEN) return false;
    if (liveRequest && (!refresh || liveRequest.refresh)) return true;
    const id = ++liveRequestId;
    try {
      activeSocket.send(JSON.stringify({ type: 'live_request', id, refresh, statusDeltas: true }));
      liveRequest = { id, refresh };
      return true;
    } catch (error) { reportError(error, 'Sincronizar estado'); return false; }
  }

  function requestSync() { return requestLiveUpdates(true); }

  async function getStatus(force = false) {
    if (!force && state.status) return state.status;
    const fetchStatus = () => {
      const version = statusVersion;
      return wsRequest('status.get').then(status => {
        if (version === statusVersion) receiveStatus(status);
        return state.status ?? status;
      });
    };
    if (!statusRequest) statusRequest = (isConnected ? fetchStatus()
      : new Promise((resolve, reject) => {
        const cleanup = () => { clearTimeout(timer); stopStatus(); stopSocket(); };
        const stopStatus = on('status_updated', status => { cleanup(); resolve(status); });
        const stopSocket = on('ws_status', ({connected}) => {
          if (connected && document.hidden) { cleanup(); fetchStatus().then(resolve, reject); }
        });
        const timer = setTimeout(() => { cleanup(); reject(new Error('No se pudo conectar con QuicNet.')); }, 15000);
      })).finally(() => { statusRequest = null; });
    return statusRequest;
  }

  const androidWebView = /; wv\)/.test(navigator.userAgent);

  function scheduleReconnect() {
    if (leaving || reconnectTimer || (androidWebView && document.hidden)) return;
    reconnectTimer = setTimeout(() => { reconnectTimer = null; initWebSocket(); }, Math.min(10000, 500 * 2 ** Math.min(reconnectAttempt++, 5)));
  }

  /** Tries now instead of waiting for the next automatic attempt. */
  function reconnect() {
    clearTimeout(reconnectTimer); reconnectTimer = null;
    initWebSocket();
  }

  document.addEventListener('visibilitychange', () => {
    statusVersion++;
    if (document.hidden) {
      if (androidWebView) { clearTimeout(reconnectTimer); reconnectTimer = null; }
      liveRequest = null;
      if (activeSocket?.readyState === WebSocket.OPEN) {
        try { activeSocket.send(JSON.stringify({ type: 'live_pause' })); }
        catch (error) { reportError(error, 'Pausar actualizaciones en directo'); }
      }
    } else if (isConnected) {
      requestSync();
    } else {
      reconnect();
    }
  });

  function receiveLiveUpdates(payload) {
    if (document.hidden || payload.id !== liveRequest?.id) return;
    liveRequest = null;
    for (const {type, data} of payload.events) {
      if (type === 'status_updated' && data) {
        liveStatus = data;
        receiveStatus(data);
      }
      else if (type === 'status_delta' && data) {
        if (!liveStatus) { requestSync(); continue; }
        liveStatus = {...liveStatus, ...data.set};
        for (const key of data.remove ?? []) delete liveStatus[key];
        receiveStatus(liveStatus);
      }
      else if (type === 'update_status') receiveUpdate(data);
      else emit(type, data);
    }
    requestLiveUpdates(false);
  }

  function initWebSocket() {
    if (leaving || activeSocket && [WebSocket.OPEN, WebSocket.CONNECTING].includes(activeSocket.readyState)) return;
    try {
      const protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
      const csrfParam = window.__qp_csrf ? `?csrf=${encodeURIComponent(window.__qp_csrf)}` : '';
      const wsUrl = `${protocol}//${location.host}/ws${csrfParam}`;
      const socket = new WebSocket(wsUrl);
      activeSocket = socket;
      socket.binaryType = 'arraybuffer';

      socket.onopen = () => {
        if (socket !== activeSocket || leaving) return;
        isConnected = true;
        reconnectAttempt = 0; liveRequest = null; liveStatus = null;
        state.updates = null;
        window.QuicNetDiagnostics?.setTransport(entry => {
          if (activeSocket?.readyState !== WebSocket.OPEN || activeSocket.bufferedAmount > 256 * 1024) return false;
          activeSocket.send(JSON.stringify({ type: 'client_log', data: entry })); return true;
        });
        requestSync();
        emit('ws_status', { connected: true });
      };

      socket.onmessage = (evt) => {
        if (socket !== activeSocket || leaving) return;
        try {
          if (evt.data instanceof ArrayBuffer) {
            emit('ws_binary', evt.data);
            return;
          }
          const payload = JSON.parse(evt.data);
          if (payload && payload.type) {
            if (payload.type === 'live_updates') { receiveLiveUpdates(payload); return; }
            if (payload.type === 'response') {
              const pending = pendingRequests.get(payload.id);
              if (!pending) return;
              clearTimeout(pending.timer); pendingRequests.delete(payload.id);
              if (payload.success) {
                if (pending.command.startsWith('updates.')) receiveUpdate(payload.data);
                pending.resolve(payload.data);
              } else {
                const error = new Error(payload.error || 'No se pudo completar la operación.');
                reportError(error, 'WebSocket ' + pending.command); pending.reject(error);
              }
              return;
            }
            if (payload.type === 'status_updated') { if (payload.data && !document.hidden) receiveStatus(payload.data); return; }
            if (payload.type === 'update_status') { if (!document.hidden) receiveUpdate(payload.data); return; }
            emit(payload.type, payload.data);
          }
        } catch (error) { reportError(error, 'Procesar mensaje WebSocket'); }
      };

      socket.onclose = event => {
        if (socket !== activeSocket) return;
        activeSocket = null;
        window.QuicNetDiagnostics?.setTransport(null);
        if (!leaving && (event.code !== 1000 || pendingRequests.size))
          reportError(new Error(`Conexión cerrada (código ${event.code}, ${event.wasClean ? 'cierre normal' : 'interrumpida'}). ${event.reason || ''}`), 'WebSocket', 'warn');
        isConnected = false;
        liveRequest = null;
        rejectPendingRequests();
        emit('ws_status', { connected: false });
        scheduleReconnect();
      };

      socket.onerror = () => {
        if (socket !== activeSocket || leaving) return;
        reportError(new Error('Error de conexión WebSocket.'), 'WebSocket');
        try { socket.close(); } catch (e) { }
      };
    } catch (e) {
      reportError(e, 'Abrir WebSocket');
      scheduleReconnect();
    }
  }

  async function api(path, options = {}) {
    const isRead = !options.method || options.method === 'GET';
    if (isRead && path === '/api/status') return getStatus();
    const response = await fetch(path, { ...options, signal: options.signal || (isRead ? AbortSignal.timeout(15000) : undefined) });
    let data = {};
    try {
      const body = response.status === 204 || response.status === 205 ? '' : await response.text();
      if (body.trim()) data = JSON.parse(body);
    } catch (cause) {
      const error = new Error('La aplicación devolvió una respuesta JSON no válida.', { cause });
      error.status = response.status;
      reportError(error, 'Respuesta API ' + path.split('?')[0]); throw error;
    }
    if (!response.ok || data?.success === false) {
      const error = new Error(data?.error || `No se pudo completar la solicitud (${response.status}).`);
      error.status = response.status;
      error.details = data;
      reportError(error, 'API ' + path.split('?')[0]); throw error;
    }
    return data;
  }

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function clear(node) { while (node.firstChild) node.removeChild(node.firstChild); }

  function canonicalId(value) {
    if (!value) return '—';
    const s = String(value).trim();
    if (/^[0-9a-fA-F]{16,64}$/.test(s)) {
      return s.slice(0, 16).toLowerCase();
    }
    if (/^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/.test(s)) {
      return s.replace(/-/g, '').slice(0, 16).toLowerCase();
    }
    try {
      const b64 = s.replace(/-/g, '+').replace(/_/g, '/');
      const bin = atob(b64);
      let hex = '';
      for (let i = 0; i < Math.min(bin.length, 8); i++) {
        hex += bin.charCodeAt(i).toString(16).padStart(2, '0');
      }
      if (hex.length >= 8) return hex.slice(0, 16).toLowerCase();
    } catch { }
    return s.slice(0, 16).toLowerCase();
  }

  function shortId(value, size = 16) { return canonicalId(value); }
  const avatarImages = new Map();
  function paintAvatar(host, peer, snapshot = state.status, slot = '') {
    if (!host) return;
    const presence = window.QP?.userPresence?.(peer, snapshot);
    if (presence) host.title = `${peer?.name || 'Contacto'} · ${QP.markPresence(host, peer, presence)}`;
    const privatePeer = peer?.isTor || peer?.networkType === 'Tor' || peer?.activeTransport?.toLowerCase() === 'tor' || peer?.onionAddress;
    const version = (privatePeer ? snapshot?.torAvatars : snapshot?.avatars)?.[peer?.id];
    const canShowPhoto = !privatePeer || peer?.isTrusted === true || peer?.id === snapshot?.node?.torId;
    const url = canShowPhoto && /^[0-9a-f-]{36}$/i.test(peer?.id || '') && /^[0-9a-f]{64}$/i.test(version || '')
      ? `/api/profile/avatar/${peer.id}?v=${version}${privatePeer ? '&network=tor' : ''}` : '';
    const key = slot ? `${slot}:${peer?.id || ''}` : '';
    if (key && !url) avatarImages.delete(key);
    const cached = key ? avatarImages.get(key) : null;
    if (url && cached?.getAttribute('src') === url) { if (cached.parentElement !== host) host.replaceChildren(cached); return; }
    const previous = host.querySelector('img');
    if (url && previous?.getAttribute('src') === url) return;
    host.textContent = initials(peer?.name || 'QuicNet');
    if (!url) return;
    const image = document.createElement('img'); image.src = url; image.alt = ''; image.loading = 'lazy'; image.decoding = 'async';
    image.addEventListener('error', () => {
      if (key && avatarImages.get(key) === image) avatarImages.delete(key);
      if (image.parentElement) image.parentElement.textContent = initials(peer?.name || 'QuicNet');
    }, { once: true });
    // Preserve the image element when telemetry rebuilds a row, so animation does not restart.
    if (key) {
      avatarImages.delete(key); avatarImages.set(key, image);
      if (avatarImages.size > 512) avatarImages.delete(avatarImages.keys().next().value);
    }
    host.replaceChildren(image);
  }

  function initials(name) {
    const parts = String(name || 'P').trim().split(/\s+/).filter(part => /[\p{L}\p{N}]/u.test(part));
    return (parts.length > 1 ? parts[0][0] + parts[1][0] : parts[0]?.slice(0, 2) || 'P').toUpperCase();
  }
  function peerMeta(peer) {
    if (peer.isTor) return peer.onionAddress || 'Tor peer';
    return peer.endpoint || (peer.addresses || []).join(', ') || shortId(peer.id, 14);
  }
  function peerInConnectionMode(peer, status = state.status) {
    const tor = !!(peer.isTor || peer.networkType === 'Tor' || peer.onionAddress);
    const service = status?.[tor ? 'tor' : 'wan'];
    return !!(service?.desiredEnabled ?? service?.enabled ?? service?.isStarted ?? service?.running ?? !tor);
  }
  function trusted(status) { return (status.peers || []).filter(p => p.isTrusted && peerInConnectionMode(p, status)); }
  function findPeer(status, id) { return (status.peers || []).find(p => p.id === id); }
  function button(label, style = '', handler) {
    const node = el('button', `btn sm ${style}`.trim(), label);
    if (handler) node.addEventListener('click', handler);
    return node;
  }
  // Every dialog header closes with this button.
  function closeButton(handler) {
    const node = button('', 'dialog-close', handler);
    node.type = 'button';
    node.title = 'Cerrar';
    node.setAttribute('aria-label', 'Cerrar');
    node.innerHTML = '<svg class="icon ui-icon" viewBox="0 0 24 24" aria-hidden="true"><use href="#presence-icon-close"/></svg>';
    return node;
  }
  function toast(message, kind = '', action = null) {
    if (kind === 'error' || kind === 'warn' || kind === 'warning') reportError(new Error(message), 'Aviso de interfaz', kind === 'error' ? 'error' : 'warn');
    if (kind === 'error' || kind === 'warn' || kind === 'warning' || action?.noticeId != null) {
      emit('notice_history', { message, type: kind, id: action?.noticeId, category: action?.category, tag: action?.tag });
    }
    if (kind === 'error') return;
    const node = el('div', `toast ${kind}`.trim());
    node.setAttribute('role', 'status');
    if (action?.chatPeerId) node.dataset.chatPeerId = action.chatPeerId;
    if (action?.tag) {
      for (const shown of [...toastHost.children]) if (shown.dataset.tag === action.tag) shown.remove();
      node.dataset.tag = action.tag;
    }
    const person = action?.peerId && [...(state.status?.peers || []), ...(state.status?.savedPeers || [])].find(peer => peer.id === action.peerId);
    if (person) { const photo = el('span', 'toast-photo'); paintAvatar(photo, person); node.classList.add('has-photo'); node.append(photo); }
    const copy = el('span', 'toast-copy', action?.title ? undefined : message);
    if (action?.title) copy.append(el('strong', '', action.title), ' ', el('span', '', action.text));
    node.append(copy);
    if (action?.href) {
      try {
        const target = new URL(action.href, location.origin);
        if (target.origin === location.origin && target.protocol === location.protocol) {
          const open = el('button', 'toast-action', action.label || 'Abrir');
          open.type = 'button';
          open.addEventListener('click', () => { navigate(target.pathname + target.search + target.hash); node.remove(); action.opened?.(); });
          node.appendChild(open);
        }
      } catch { /* Invalid notification links must never navigate away from the app. */ }
    }
    const close = el('button', 'toast-close', '×');
    close.setAttribute('aria-label', 'Cerrar aviso');
    close.onclick = () => node.remove();
    node.appendChild(close);
    toastHost.appendChild(node);
    // Bound transient feedback without taking space from the workspace.
    while (toastHost.children.length > 3) toastHost.firstElementChild.remove();
    let timer;
    const pause = () => clearTimeout(timer);
    const resume = () => {
      pause();
      timer = setTimeout(() => { if (!node.matches(':hover') && !node.contains(document.activeElement)) node.remove(); }, action ? 8000 : 5000);
    };
    node.addEventListener('mouseenter', pause); node.addEventListener('mouseleave', resume);
    node.addEventListener('focusin', pause); node.addEventListener('focusout', resume);
    resume();
  }
  async function copy(text, {notify = true} = {}) {
    if (!text) {
      if (notify) toast('El código todavía no está disponible.', 'warn');
      return false;
    }
    try {
      await navigator.clipboard.writeText(text);
      if (notify) toast('Copiado al portapapeles');
      return true;
    } catch {
      if (notify) toast('No se pudo copiar. Selecciona el código y cópialo manualmente.', 'error');
      return false;
    }
  }
  function setText(id, value) { const node = document.getElementById(id); if (node) node.textContent = value ?? ''; }
  let unavailableSequence = 0;
  // Un ajuste que ahora no se puede usar se ve apagado entero, dice qué le falta y lo explica al dejar el ratón
  // encima. `block` es su fila; con `reason` vacío vuelve a la normalidad. No desactiva los controles.
  function setUnavailable(block, reason, help = '') {
    if (!block) return;
    let note = block.querySelector('.set-blocked');
    if (!reason) {
      if (!note) return;
      for (const control of block.querySelectorAll('[aria-describedby]'))
        control.setAttribute('aria-describedby', control.getAttribute('aria-describedby').split(' ').filter(id => id !== note.id).join(' '));
      note.remove();
      block.classList.remove('is-unavailable');
      block.removeAttribute('title');
      return;
    }
    if (!note) {
      note = el('small', 'set-blocked');
      note.id = 'unavailable-' + ++unavailableSequence;
      (block.querySelector('.set-copy, :scope > span') || block).append(note);
      for (const control of block.querySelectorAll('input, button, select'))
        control.setAttribute('aria-describedby', [control.getAttribute('aria-describedby'), note.id].filter(Boolean).join(' '));
    }
    if (note.textContent !== reason) note.textContent = reason;
    block.classList.add('is-unavailable');
    block.title = help || reason;
  }
  function safeDataUrl(value, kind) {
    const data = typeof value === 'string' ? value : '';
    if (!data.startsWith('data:') || data.length > 35 * 1024 * 1024) return '';

    const commaIdx = data.indexOf(',');
    if (commaIdx === -1) return '';

    const header = data.slice(0, commaIdx);
    const colonIdx = header.indexOf(':');
    if (colonIdx === -1) return '';

    // Must be base64 data url
    if (!/;base64\s*$/i.test(header)) return '';

    // Extract mime type (e.g. "audio/webm;codecs=opus" -> "audio/webm", or "image/png")
    const mimeSection = header.slice(colonIdx + 1, header.length - 7); // strip ;base64 from the end
    const mime = mimeSection.split(';')[0].trim().toLowerCase();

    // Disallow dangerous executable web content
    if (['text/html', 'application/xhtml+xml', 'image/svg+xml', 'application/javascript', 'text/javascript'].includes(mime)) {
      return '';
    }

    if (kind === 'image') return /^(image\/(png|jpeg|jpg|gif|webp|bmp|avif|x-icon))$/.test(mime) ? data : '';
    if (kind === 'audio') return mime.startsWith('audio/') ? data : '';
    if (kind === 'video') return mime.startsWith('video/') ? data : '';
    if (kind === 'file') return data;
    return data;
  }

  function formatPingStatus(peer) {
    if (!peer) return '—';
    const unresponsive = Number(peer.unresponsiveSeconds ?? peer.lastSeenSecondsAgo ?? 99999);
    const ping = peer.ping !== null && peer.ping !== undefined ? Number(peer.ping) : null;

    if (unresponsive > 10) {
      return `Sin respuesta (${formatDuration(unresponsive)})`;
    }
    if (ping !== null && !isNaN(ping) && ping >= 0) {
      return `${ping} ms`;
    }
    if (unresponsive <= 10) {
      return ping !== null ? `${ping} ms` : `< 1 ms`;
    }
    return '—';
  }

  function sendBinary(data, maxBufferedAmount) {
    if (activeSocket && activeSocket.readyState === WebSocket.OPEN) {
      if (Number.isFinite(maxBufferedAmount) && activeSocket.bufferedAmount > maxBufferedAmount) {
        return false;
      }
      activeSocket.send(data);
      return true;
    }
    return false;
  }

  window.QP = {
    api, el, clear, canonicalId, shortId, initials, paintAvatar, fmtBytes, peerMeta, peerInConnectionMode, trusted, findPeer,
    button, closeButton, toast, copy, setText, setUnavailable, safeDataUrl, on, off, emit, formatDuration, formatPingStatus, formatPorts, parsePorts,
    sendBinary, navigate, requestSync, reconnect, getStatus, wsRequest, wsNotify, reportError, state,
    get capabilities() { return capabilities; },
    get currentPage() { return currentPage; },
    get isWsConnected() { return isConnected; }
  };
})();
